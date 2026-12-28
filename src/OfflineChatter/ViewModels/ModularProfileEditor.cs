using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed record ModularChoice(string Id, string Title);

public sealed partial class ModularField : ObservableObject
{
    private readonly ModularSettings _settings;
    private readonly Action _changed;
    private readonly string _key;
    public ModularField(ModularSettings settings, Action changed, string key, string? options = null, bool file = false, bool hint = false)
    {
        _settings = settings;
        _changed = changed;
        _key = key;
        File = file || key == "Cache";
        Title = L.Get("Runner_" + key);
        Hint = hint ? L.Get("Runner_" + key + "Hint") : null;
        Choices = options?.Split('|').Select(s => new ModularChoice(s, s switch
        {
            "" or "auto" => L.Get("Runner_auto"),
            "true" => L.Get("Common_Yes"), "false" => L.Get("Common_No"),
            "on" or "off" or "layers" or "tp" or "ep" or "replicas" or "ram" or "nvme" or "vram" or "project" or "add" or "no" =>
                L.Get("RunnerOption_" + s),
            _ => s
        })).ToArray();
    }
    public string Title { get; }
    public string? Hint { get; }
    public bool File { get; }
    public ModularChoice[]? Choices { get; }
    public bool IsChoice => Choices != null;

    public string Value
    {
        get => _settings.Value(_key, Choices?.FirstOrDefault()?.Id ?? "");
        set
        {
            if (value == null || value == Value) return;
            if (value == "" || value == Choices?.FirstOrDefault()?.Id) _settings.Remove(_key);
            else _settings[_key] = value;
            OnPropertyChanged();
            _changed();
        }
    }

    [RelayCommand]
    private void Pick()
    {
        if (_key == "Cache")
        {
            var folder = Dialogs.PickFolder(Title, Value);
            if (folder != null) Value = folder;
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Title, CheckFileExists = true, Multiselect = _key == "Cvec",
            Filter = _key == "Config" ? "JSON|*.json" : "GGUF, NCB, SafeTensors, PACK|*.gguf;*.ncb;*.safetensors;*.pack;*.bin|*.*|*.*"
        };
        if (dlg.ShowDialog() == true) Value = string.Join(";", dlg.FileNames);
    }
}

public sealed class ModularProfileEditor
{
    public string Title { get; }
    public string Hint { get; }
    public List<ModularField> Main { get; } = new();
    public List<ModularField> Vectors { get; } = new();
    public List<ModularField> Advanced { get; } = new();
    public bool IsTundra { get; }

    public ModularProfileEditor(EngineInstall engine, LaunchProfile profile, Action changed)
    {
        Title = engine.DisplayName;
        IsTundra = engine.Manifest.Family == EngineFamily.Tundra;
        Hint = L.Get(IsTundra ? "Runner_Tundra" : "Runner_Strata");
        var settings = IsTundra ? profile.Tundra : profile.Strata;
        var shape = engine.Manifest.Shape;
        ModularField Field(string key, string? values = null, bool file = false, bool hint = false) =>
            new(settings, changed, key, values, file, hint);
        if (IsTundra)
            Main.Add(Field("Family", "auto|qwen4|ud|flash|coder|hy41|hy40|glimmer|inkling|nano|nano-gguf|dsv41"));
        else if (shape == "qwen") Main.Add(Field("Family", "auto|qwen|swift|coder|unsloth|gyro|qwen36|ornith"));
        Main.Add(Field("Split", IsTundra ? "auto|layers|tp|ep" : "auto|layers|replicas"));
        Main.Add(Field("Devices", hint: true));
        if (IsTundra || shape is "qwen" or "ling32")
            Main.Add(Field("Placement", IsTundra || shape == "ling32" ? "auto|ram|nvme|vram" : "auto|ram|nvme", hint: true));
        Main.Add(Field("Vision", "auto|gpu|cpu|no"));
        Main.Add(Field("Draft", IsTundra ? "auto|mtp|dflash2|dfly|dspark|off" : "auto|mtp|dflash2|dfly2|dspark|off"));
        if (IsTundra)
        {
            Vectors.Add(Field("Projection", "auto|project|add|off", hint: true));
            Vectors.Add(Field("Cvec", file: true, hint: true));
            Vectors.Add(Field("Scale", hint: true));
            Vectors.Add(Field("Layers", hint: true));
            Vectors.Add(Field("Adapter", file: true));
        }
        Advanced.Add(Field("Cache", hint: true));
        Advanced.Add(Field("LayerSplit", hint: true));
        if (IsTundra || shape is "qwen" or "q4_lite" or "glimmer" or "dsv41")
            Advanced.Add(Field("Kv", IsTundra ? "|int8|q4_0|k8v4|fp16" : "|int8|q4_0|k8v4|fp16|fp8|k8v8|bf16|q8_0|q5_0|q4_1|nvfp4"));
        if (IsTundra || shape == "q4_lite") Advanced.Add(Field("DrafterPath", file: true));
        if (IsTundra)
        {
            foreach (var key in new[] { "NoCache", "NoThinking", "NoTools" }) Advanced.Add(Field(key, "false|true"));
        }
        else
        {
            Advanced.Add(Field("Quant", hint: true));
            Advanced.Add(Field("Reserve"));
            if (shape == "qwen") Advanced.Add(Field("PeerReserve"));
            if (shape is "qwen" or "ling32") Advanced.Add(Field("RamBudget"));
            if (shape == "ling32")
            {
                Advanced.Add(Field("VramBudget"));
                Advanced.Add(Field("CpuWorkers"));
                Advanced.Add(Field("ExpertSkip", "|off|medium"));
                Advanced.Add(Field("Turbo", "false|true", hint: true));
            }
            if (shape == "q4_lite")
            {
                Advanced.Add(Field("Loop", "|on|off"));
                Advanced.Add(Field("Ple", "|q4|q8|bf16"));
            }
            if (shape is "q4_lite" or "ling32") Advanced.Add(Field("Thinking", "|on|off"));
            Advanced.Add(Field("Effort", "|off|low|medium|high|xhigh|max"));
            Advanced.Add(Field("VisionTokens"));
            Advanced.Add(Field("Streaming", "|on|off"));
            Advanced.Add(Field("Vocab", "|cyrillic|en|cjk|fr|latin|arabic"));
            if (shape == "qwen")
            {
                Advanced.Add(Field("Rope", "|none|linear|yarn"));
                Advanced.Add(Field("RopeScale"));
            }
            Advanced.Add(Field("NoRemote", "false|true"));
            Advanced.Add(Field("SpeedProjection", "|on|off"));
        }
        Advanced.Add(Field("MaxQueue"));
        Advanced.Add(Field("QueueTimeout"));
        Advanced.Add(Field("BatchGroups"));
        Advanced.Add(Field("Telemetry", "false|true"));
        Advanced.Add(Field("NativeArgs", hint: true));
    }
}
