"""Local-only adapter for the two upstream Windows terminal distributions."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

plan = json.loads(os.environ.pop("OC_PLAN"))
api_key = os.environ.pop("STRATA_API_KEY")
root = Path.cwd()
tundra = plan["Family"] == "Tundra"
terminal = root / "terminal" if tundra else root
model = Path(plan["Model"]).resolve(strict=True)
devices = plan["Devices"]
cache = Path(plan["Cache"])
shape = plan["Shape"]
ctx = plan["Context"]
sys.path.insert(0, str(terminal))
os.environ.update(STRATA_NO_AUTO_UPDATE="1", STRATA_NO_ACQUIRE="1", STRATA_CONTROL_INSTALL="1",
                  STRATA_NEED_ENGINE="1", STRATA_COMPONENTS_DIR=str(root / "components"),
                  HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", PIP_NO_INDEX="1")
if not tundra:
    os.environ["STRATA_REQUIRE_SIGNED_COMPONENTS"] = "1"
    os.environ["STRATA_ENGINE_BACKEND"] = plan["Backend"]


def local_only(event, args):
    if event in ("socket.connect", "socket.getaddrinfo", "socket.sendto"):
        raise OSError("Offline Chatter: use local model files")


def atomic(path, data):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    tmp.replace(path)


def prompt_family():
    if plan["ModelFamily"] != "auto":
        return plan["ModelFamily"]
    name = (model.parent.parent.name + "/" + model.parent.name + "/" + model.name).lower()
    if tundra and model.name.startswith("consolidated") and model.suffix == ".safetensors":
        return "nano"
    if not tundra and shape != "qwen":
        return {"glimmer":"glimmer", "hy4":"hy4-flash", "nemochonk":"nemochonk", "ling32":"ling-3.2-air",
                "inkling2":"inkling-2-mini", "q4_lite":"qwen4-35b-a3b", "dsv41":"deepseek41"}[shape]
    for pattern, family in (("inkling", "inkling"), ("glimmer", "glimmer"), ("hy4.1", "hy41"), ("hy4", "hy40"),
                            ("deepseek-v4", "dsv41"), ("nemochonk", "nano-gguf"), ("mistral-5", "nano-gguf"),
                            ("qwen4", "ud" if "ud-" in name else "qwen4"), ("qwen3.6", "qwen36"),
                            ("ornith", "ornith"), ("coder", "coder"), ("swift", "swift"), ("gyro", "gyro"),
                            ("qwen3.8", "flash" if tundra else ("unsloth" if "ud-" in name else "qwen"))):
        if pattern in name:
            return family
    raise ValueError(f"{plan['Family']}: {model.name} · select a supported model family or a prepared run config")


def lookup(folder, pattern, required=True):
    matches = sorted(folder.glob(pattern))
    if not matches and not required:
        return None
    if len(matches) != 1:
        raise ValueError(f"{folder} · expected one {pattern}, found {len(matches)}")
    return str(matches[0])


def stamp_of(path):
    stat = path.stat()
    return [str(path), stat.st_mtime_ns, stat.st_size]


def cache_id(stamp):
    return hashlib.sha256(json.dumps(stamp).encode()).hexdigest()[:20]


def packed_qwen(lite):
    # A context/GPU/vector change must not make another multi-GB copy of the same model.
    tools = terminal / "tools"
    dest = cache / ("pack-" + cache_id([stamp_of(model), stamp_of(tools / "iq_pack.py"), lite]))
    native = dest / "trunk40.gguf" if lite else model
    pack = dest / "pack"
    if not (dest / "complete").is_file() or not native.is_file() or not (pack / "tokenizer").is_dir():
        dest.mkdir(exist_ok=True)
        if lite:
            subprocess.run([sys.executable, "-EsB", tools / "qwen4_split_gguf.py", "--gguf", model, "--out", native], check=True)
        subprocess.run([sys.executable, "-EsB", tools / "iq_pack.py", "--gguf", native, "--out", pack, "--compat-bf16"], check=True)
        atomic(dest / "complete", True)
    return str(native), pack


def prepare_tundra():
    family = prompt_family()
    folder = model.parent
    if folder.name.lower() == "gsq-rco-gguf" or folder.name.lower().startswith(("maya-", "ud-", "iq", "q2_")):
        folder = folder.parent
    if folder.parent.name.lower() == "angelslim":
        folder = folder.parent.parent
    if family == "hy41":
        n = len(devices) or 1
        args = [sys.executable, root / "configs/launch.py", str(n), "--weights", folder, "--print-config",
                "--context", str(ctx or 8192), "--model", model.parent.name]
        if plan["Vision"] == "no":
            args.append("--no-vision")
        elif plan["Vision"] in ("gpu", "cpu"):
            args += ["--vision-mode", plan["Vision"]]
        env = os.environ.copy()
        env["ENGINE"] = str(root / "tundra-hy4.exe")
        if devices:
            env["CUDA_VISIBLE_DEVICES"] = ",".join(map(str, devices))
        cfg = json.loads(subprocess.check_output(args, env=env, encoding="utf8"))
        cfg["cwd"] = str(root)
        return cfg
    tok = folder / "tokenizer"
    cfg = dict(backend="cuda", cwd=str(root), model_name=family)
    native = str(model)
    vision = None if plan["Vision"] == "no" else plan["Mmproj"] or lookup(folder, "mmproj*.gguf", False)
    draft = plan["DrafterPath"]
    size = str(ctx or 8192)
    if family in ("qwen4", "ud", "coder", "flash"):
        exe = "tundra"
        lite = family in ("qwen4", "ud")
        shard = model.with_name(model.name.replace("-00001-of-", "-00002-of-"))
        ple = lookup(folder, "ngram/*.gguf", False) if family == "qwen4" else None
        if not ple:
            if shard == model or not shard.is_file():
                raise FileNotFoundError(f"PLE · {shard}")
            ple = str(shard)
        native, pack = packed_qwen(lite)
        tok = pack / "tokenizer"
        args = ["--pack", str(pack), "--native", native, "--ple-gguf", ple, "--ple-io", "ram" if lite else "direct",
                "--max-context", size, "--kv", plan["Kv"] or "int8", "--expert-cache", "auto"]
        if plan["Projection"] != "add":
            args += ["--cvec-mode", "project", "--cvec-dir", "per-layer"]
        profile = lookup(folder, "expert-profile*.bin", False)
        if profile:
            args += ["--expert-profile", profile]
        draft = draft or lookup(folder, "dflash*.pack", False)
        if draft and plan["Draft"] != "off":
            cfg.update(drafting="dflash2", draft_model=draft, draft_tap="block-input")
        else:
            cfg["drafting"] = "off"
        if vision:
            args += ["--vision"]
            cfg["vision"] = dict(exe=str(root / "tundra-vision.exe"), model=native, mmproj=vision, gpu=plan["Vision"] == "gpu")
    elif family == "inkling":
        exe = "tundra-inkling"
        cfg["arch"] = "inkling2_loop"
        args = ["--native", native, "--max-context", size]
        if vision:
            args += ["--vision", vision]
        draft = draft or lookup(folder, "dspark*.gguf", False)
        if draft and plan["Draft"] != "off":
            args += ["--dspark", draft, "--draft", "dspark"]
    elif family == "glimmer":
        exe = "tundra-glimmer"
        if (folder / "packed-int4/tokenizer.json").exists():
            tok = folder / "packed-int4"
        cfg["arch"] = "muse-glimmer"
        args = ["--model", native, "--ctx", size]
        draft = draft or lookup(model.parent, "dflash*.gguf", False)
        if draft and plan["Draft"] != "off":
            args += ["--draft", draft]
        if not vision and plan["Vision"] != "no":
            vision = lookup(model.parent, "mmproj*.gguf", False)
        if vision:
            device = "gpu" if plan["Vision"] == "gpu" else "cpu"
            args += ["--mmproj", vision, "--vision-mode", device]
            cfg.update(glimmer_mmproj=vision, glimmer_vision_device=device)
    elif family in ("nano", "nano-gguf"):
        cfg["arch"] = "nemochonk"
        if (folder / "tekken.json").exists():
            tok = folder
        if family == "nano":
            exe = "tundra-nemochonk-sm86"
            args = ["--model", str(folder), "--ctx", size, "--placement", "split", "--dense-quant", "q6all",
                    "--split-fast", "--cpu-q8", "--mtp", "1"]
        else:
            exe = "tundra-nemochonk"
            args = ["--model", native, "--ctx", size]
            draft = draft or lookup(folder, "mtp*.gguf", False)
            if draft:
                args += ["--mtp", "1", "--mtp-gguf", draft]
            if vision:
                args += ["--mmproj", vision]
    elif family == "hy40":
        exe = "tundra-hy4"
        cfg["arch"] = "hy4-flash"
        args = ["--native", native, "--hy41-direct", "--context", size, "--expert-vram", "12.5", "--engram-mode", "nvme"]
        if vision:
            args += ["--vision-shard", vision]
    elif family == "dsv41":
        exe = "tundra-dsv41"
        cfg["arch"] = "deepseek41"
        args = ["--model", native, "--engram", lookup(folder, "*Engram*.gguf"), "--max-context", size]
        if vision:
            args += ["--mmproj", vision]
    else:
        raise ValueError("Tundra · " + family)
    cfg.update(exe=str((root / (exe + ".exe")).resolve(strict=True)), args=args, tokenizer=str(tok))
    return cfg


def ling_folder():
    # The published Strata model is split into two Hugging Face objects. Verify before exposing the joined file.
    from strata_control import ling32_family as ling
    folder = cache / ("ling-" + cache_id([stamp_of(model), stamp_of(model.with_suffix(".part-ab"))]))
    folder.mkdir(exist_ok=True)
    dst = folder / ling.MODEL_FILE
    expected, digest = ling.FILES[ling.MODEL_FILE]
    if not dst.exists():
        if shutil.disk_usage(folder).free < expected:
            raise OSError("not enough free disk space for Ling 3.2")
        tmp = dst.with_suffix(".joining")
        try:
            sha = hashlib.sha256()
            with tmp.open("wb") as stream:
                for part in (model, model.with_suffix(".part-ab")):
                    with part.open("rb") as src:
                        for chunk in iter(lambda: src.read(4 * 1024**2), b""):
                            sha.update(chunk)
                            stream.write(chunk)
            if tmp.stat().st_size != expected or sha.hexdigest() != digest:
                raise ValueError(f"{dst.name} · SHA-256")
            tmp.replace(dst)
        finally:
            tmp.unlink(missing_ok=True)
    for name in (ling.VISION_FILE, ling.MTP_FILE):
        src = model.parent / name
        if src.is_file() and not (folder / name).exists():
            shutil.copyfile(src, folder / name)
    return folder


def prepare_strata(work):
    os.environ.update(STRATA_INSTALL_DIR=str(work), STRATA_SETTINGS_FILE=str(work / "settings.json"),
                      STRATA_UPDATE_FEED=str(work), STRATA_DATA_DIR=str(work / "data"))
    import setup
    family = prompt_family()
    quant = plan["Quant"]
    tables = [setup.OWN_PATH_FAMILIES, setup.QWEN4_FAMILIES, setup.HY4_FAMILIES, setup.INKLING_FAMILIES,
              setup.LING32_FAMILIES, setup.GLIMMER_FAMILIES, setup.NEMOCHONK_FAMILIES, setup.DSV41_FAMILIES]
    custom = family in setup.custom_models.SUPPORTED_FAMILIES
    if family in setup.FAMILIES:
        candidates = [m for m, info in setup.MODELS.items() if family in info.get("families", ("qwen", "swift"))]
        if setup.gguf_choice(model.name):
            custom = False
    else:
        group = next(table for table in tables if family in table)
        candidates = list(setup.sizes_of_family(group[family]))
    if not quant:
        name = str(model).upper()
        quant = next((q for q in sorted(candidates, key=len, reverse=True) if q.upper() in name), None)
        if not quant and len(candidates) == 1:
            quant = candidates[0]
    if not quant or quant not in candidates:
        raise ValueError(f"{family} · choose quantization: " + ", ".join(candidates))
    args = [str(root / "setup.py"), *plan["Setup"], "--family", family, "--model", quant,
            "--feed", str(work), "--data-dir", str(work / "data")]
    if custom and model.suffix.lower() == ".gguf" and family not in ("hy4-flash", "qwen4-35b-a3b"):
        args += ["--gguf-dir", str(model), "--custom-label", model.stem]
    else:
        folder = ling_folder() if model.name.endswith(".strata.part-aa") else model.parent
        args += ["--gguf-dir", str(folder)]
    if plan["Vision"] == "auto" and not plan["Mmproj"] and not any(model.parent.glob("mmproj*.gguf")):
        args += ["--vision", "no"]
    if plan["Draft"] == "auto" and not plan["DrafterPath"] and family in setup.FAMILIES:
        args += ["--mtp", "off"]
    sys.argv = args
    if setup.main() or not setup._RUN_CONFIGS:
        raise RuntimeError(f"Strata · {model.name} · no local profile")
    return json.loads(setup._RUN_CONFIGS[-1].read_text(encoding="utf-8-sig"))


def imported(path):
    if path.stat().st_size > 1024 * 1024:
        raise ValueError(f"{path.name} · 1 MiB")
    source = json.loads(path.read_text(encoding="utf-8-sig"))
    # Treat a run config as model data. Never take programs, hooks, keys, or network policy from it.
    if not isinstance(source.get("args"), list) or not all(isinstance(s, str) for s in source["args"]):
        raise ValueError(f"{path.name} · args")
    cfg = {key:source[key] for key in ("args", "tokenizer", "arch", "model_name", "gpu", "gpu_order", "layer_split",
           "drafting", "draft_model", "draft_tap", "draft_vocab", "mtp", "model", "context", "vision_tokens",
           "glimmer_mmproj", "glimmer_vision_device", "nemochonk_dmtp5", "parallel", "layer_count",
           "shape_title", "base_family", "base_model", "custom", "sampling") if key in source}
    cfg.update(cwd=str(root), backend=plan["Backend"])
    if tundra:
        name = Path(source["exe"]).stem.lower()
        if name not in ("tundra", "tundra-glimmer", "tundra-inkling", "tundra-hy4", "tundra-dsv41",
                        "tundra-nemochonk", "tundra-nemochonk-sm86"):
            raise ValueError("Tundra · exe")
        cfg["exe"] = str((root / (name + ".exe")).resolve(strict=True))
        cfg["env"] = {k:v for k,v in source.get("env", {}).items()
                      if k.startswith(("TUNDRA_HY41_", "TUNDRA_HY4_", "STRATA_HY4_")) and isinstance(v,str)}
    else:
        from strata_control import shape_engine
        cfg["exe"] = "component:" + ("strata-engine" if shape == "qwen" else shape_engine.component_id(shape))
    if isinstance(source.get("vision"), dict):
        cfg["vision"] = {k:v for k,v in source["vision"].items() if k in ("mmproj","model","gpu","threads","max_tokens")}
        cfg["vision"]["exe"] = str(root / "tundra-vision.exe") if tundra else "component:strata-vision"
    return cfg


def configure(cfg):
    args = cfg["args"]
    if devices and (tundra or plan["Config"] or model.suffix.lower() == ".json"):
        if plan["Split"] in ("tp", "ep") or (tundra and cfg.get("arch") == "hy4-flash"):
            cfg.setdefault("env", {}).update(CUDA_VISIBLE_DEVICES=",".join(map(str,devices)), CUDA_DEVICE_ORDER="PCI_BUS_ID")
        else:
            cfg.update(gpu=devices[0] if len(devices) == 1 else devices, gpus_asked=True, gpu_order="as_given")
            if len(devices) > 1:
                if plan["Split"] == "replicas":
                    cfg["replicas"] = len(devices)
                elif cfg.get("arch") in ("nemochonk","muse-glimmer") and tundra:
                    args += ["--gpus", str(len(devices))]
                else:
                    cfg["layer_split"] = plan["LayerSplit"] or "auto"
    if plan["Parallel"] and not any(s in args for s in ("--slots", "--batch")):
        cfg["parallel"] = plan["Parallel"]
    if cfg.get("vision") and isinstance(cfg["vision"], dict) and plan["Mmproj"] and plan["Vision"] != "no":
        cfg["vision"]["mmproj"] = plan["Mmproj"]
    if plan["Alias"]:
        cfg["model_name"] = plan["Alias"]
    if plan["Native"]:
        args.extend(plan["Native"])
    for k in ("api_key", "api_keys", "mcp_servers", "before_load", "cors_origins", "telemetry_read_key", "open_browser"):
        cfg.pop(k, None)
    return cfg


def main():
    sys.addaudithook(local_only)
    if devices and tundra and plan["Split"] in ("tp", "ep"):
        os.environ.update(CUDA_VISIBLE_DEVICES=",".join(map(str,devices)), CUDA_DEVICE_ORDER="PCI_BUS_ID")
    # Keep compiled packs across restarts without placing files beside the user's inputs.
    folders = [model.parent]
    if model.parent.name.lower().startswith(("iq", "ud-", "q2_", "gsq-rco", "maya-")):
        folders.append(model.parent.parent)
    inputs = [stamp_of(f) for folder in folders for f in sorted(folder.iterdir())
              if f.suffix.lower() in (".gguf", ".strata", ".pack", ".part-ab", ".safetensors") or f.name in ("ngram", "Engram", "tokenizer")]
    stamp = [str(root), stamp_of(model), inputs, plan["Setup"],
             plan["ModelFamily"], plan["Quant"], plan["Mmproj"], plan["Vision"], plan["DrafterPath"],
             plan["Kv"], plan["Projection"], plan["Draft"], devices, ctx]
    identity = cache_id(stamp)
    work = cache / identity
    work.mkdir(parents=True, exist_ok=True)
    os.environ.update(APPDATA=str(work), LOCALAPPDATA=str(work), STRATA_HOME=str(work / "home"),
                      STRATA_PROFILE_DIR=str(work / "profiles"), STRATA_RUNTIME_DIR=str(work / "runtime"),
                      STRATA_STATE_DIR=str(work / "state"))
    base = work / "prepared.json"
    if plan["Config"] or model.suffix.lower() == ".json":
        cfg = imported(Path(plan["Config"]) if plan["Config"] else model)
    elif tundra:
        cfg = prepare_tundra()
    elif base.is_file():
        cfg = json.loads(base.read_text(encoding="utf-8"))
    else:
        print(plan["Family"], "·", model.name, flush=True)
        cfg = prepare_strata(work)
        atomic(base, cfg)
    cfg = configure(cfg)
    # Use a private derived config. Neither the source profile nor the cache contains the API key.
    with tempfile.TemporaryDirectory(dir=work) as run:
        profile = Path(run) / "run.json"
        atomic(profile, cfg)
        os.environ["STRATA_API_KEY"] = api_key
        return subprocess.call([sys.executable, "-EsBu", "-X", "utf8", terminal / "strata.py", "serve",
                                "--config", profile, *plan["Serve"]], cwd=terminal)


try:
    sys.exit(main())
except Exception as error:
    print(f"{plan['Family']} · {type(error).__name__}: {error}", file=sys.stderr, flush=True)
    sys.exit(2)
