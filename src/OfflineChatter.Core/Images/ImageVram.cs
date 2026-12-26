using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OfflineChatter.Core.Images;

/// <summary>
/// Модель рабочей памяти диффузионного трансформера: один блок не делится на части, поэтому его активации должны целиком
/// поместиться в видеопамять, сколько бы весов ни было выгружено в ОЗУ. Память растёт с квадратом числа токенов
/// (выход + референсы + текст): по журналам sd-server на RTX 3070 правка 1K с одним референсом просит ~1,2 ГБ на блок,
/// «Финал в 2K» — 7,5 ГБ (8,7 ГБ с кэшем префикса), при 6,2 ГБ свободных.
/// </summary>
/// <param name="TokenPixels">Сторона квадрата пикселей на один токен (VAE ×16 и патч 2 → 32).</param>
/// <param name="MbPerKiloToken2">МБ на (1000 токенов)²; уточняется по журналу на каждой машине.</param>
public sealed record ImageVramModel(int TokenPixels, double MbPerKiloToken2);

/// <summary>Итог планирования: размер выхода и предел референсов, которые помещаются в видеопамять.</summary>
/// <param name="Reduced">Размер выхода уменьшен ради памяти.</param>
/// <param name="RefsReduced">Референсы уменьшены сильнее обычного ради памяти.</param>
public sealed record ImageVramPlan(int Width, int Height, int RefLimit, double NeedMb, double AvailableMb, bool Fits, bool Reduced, bool RefsReduced)
{
    public double UsePercent => AvailableMb > 0 ? NeedMb / AvailableMb * 100 : 0;
}

/// <summary>Замер перед генерацией: сколько видеопамяти достанется генератору и кто ещё её занимает.</summary>
public sealed record ImageVramStatus(double AvailableMb, double TotalMb, IReadOnlyList<Diagnostics.GpuProcessUsage> Others, DateTime MeasuredAt);

public static class ImageVram
{
    /// <summary>Постоянная часть: веса блока и служебные буферы, МБ.</summary>
    public const double BaseMb = 150;

    /// <summary>Токены текста и визуальные слоты кодировщика: промпт и по слоту на референс.</summary>
    public const int TextTokens = 256;
    public const int TokensPerRefSlot = 256;

    /// <summary>
    /// Какую долю доступной памяти планировать. Модель построена по нескольким точкам, а драйвер и фрагментация
    /// съедают часть свободного — без запаса «впритык» превращается в ошибку через три минуты разбора промпта.
    /// </summary>
    public const double Headroom = 0.92;

    /// <summary>
    /// Qwen-Image 2.1: 2K + референс 1280 × 800 → 5643 токена → 7 550 МБ без кэша префикса.
    /// (7550 − 150) / 5.643² ≈ 232.
    /// </summary>
    public const double QwenImage21Coefficient = 232;

    /// <summary>Наименьший предел референсов, до которого программа сама уменьшает их ради памяти: меньше — правка теряет детали.</summary>
    public const int MinAutoRefSide = 1024;

    public static ImageVramModel? DefaultModel(ImageFamily family) => family switch
    {
        ImageFamily.QwenImage21 or ImageFamily.QwenImage21Turbo => new ImageVramModel(32, QwenImage21Coefficient),
        _ => null,
    };

    /// <summary>Старые замеры включают частичные выделения CUDA и ошибки до повтора без кэша.</summary>
    public static string CalibrationKey(string? engineId, ImageFamily family) => "v2|" + family + "|" + (engineId ?? string.Empty);

    /// <summary>Модель семейства с коэффициентом, уточнённым на этой машине (если есть).</summary>
    public static ImageVramModel? ModelFor(ImageFamily family, IReadOnlyDictionary<string, double>? calibration, string? engineId)
    {
        if (DefaultModel(family) is not { } model) return null;
        return calibration != null && calibration.TryGetValue(CalibrationKey(engineId, family), out var k) && k > 0
            ? model with { MbPerKiloToken2 = k }
            : model;
    }

    public static int ImageTokens(int tokenPixels, int width, int height)
    {
        if (width <= 0 || height <= 0) return 0;
        var t = Math.Max(1, tokenPixels);
        return (int)Math.Ceiling(width / (double)t) * (int)Math.Ceiling(height / (double)t);
    }

    /// <summary>Длина последовательности внимания: выход, латенты референсов и текст со слотами картинок.</summary>
    public static int Tokens(ImageVramModel model, int width, int height, IReadOnlyCollection<(int width, int height)> refs) =>
        ImageTokens(model.TokenPixels, width, height)
        + refs.Sum(r => ImageTokens(model.TokenPixels, r.width, r.height))
        + TextTokens + TokensPerRefSlot * refs.Count;

    public static double NeedMb(ImageVramModel model, int tokens)
    {
        var k = tokens / 1000.0;
        return BaseMb + model.MbPerKiloToken2 * k * k;
    }

    public static double NeedMb(ImageVramModel model, int width, int height, IReadOnlyCollection<(int width, int height)> refs) =>
        NeedMb(model, Tokens(model, width, height, refs));

    /// <summary>Коэффициент, при котором модель даёт <paramref name="needMb"/> на <paramref name="tokens"/>.</summary>
    public static double Coefficient(double needMb, int tokens)
    {
        var k = Math.Max(1, tokens) / 1000.0;
        return Math.Max(1, (needMb - BaseMb) / (k * k));
    }

    /// <summary>
    /// Уточнение после неудачи: сервер сам назвал, сколько памяти просил блок. Это точнее любой оценки — берём как есть.
    /// </summary>
    public static double CalibrateFromFailure(double needMb, int tokens) => Coefficient(needMb, tokens);

    /// <summary>Один сбой не доказывает, что памяти требуется меньше. Снижаем оценку только после успеха.</summary>
    public static double AfterFailure(ImageVramModel model, ImageFailureReport report, int tokens)
    {
        if (report.Kind != ImageFailureKind.DiffusionVramExhausted || report.PartialAllocation ||
            report.NeedMb is not { } need || tokens < 3000) return model.MbPerKiloToken2;
        return Math.Max(model.MbPerKiloToken2, CalibrateFromFailure(need, tokens));
    }

    /// <summary>
    /// Уточнение после удачи: блок поместился в <paramref name="availableMb"/>, значит, коэффициент не больше этого.
    /// Короткие последовательности ничего не говорят о квадратичной части — их пропускаем.
    /// </summary>
    public static double CalibrateFromSuccess(double current, double availableMb, int tokens)
    {
        if (tokens < 3000 || availableMb <= BaseMb) return current;
        return Math.Min(current, Coefficient(availableMb, tokens));
    }

    /// <summary>
    /// Наибольший размер с пропорциями <paramref name="width"/> × <paramref name="height"/>, который поместится.
    /// Сначала референсы уменьшаются до 1536 и 1024 по длинной стороне (выход важнее), затем уменьшается выход.
    /// </summary>
    /// <param name="refs">Размеры референсов до уменьшения.</param>
    /// <param name="refLimit">Обычный предел длинной стороны референсов (0 — не уменьшать).</param>
    /// <param name="reduceRefs">Можно ли уменьшать референсы сильнее обычного (выключено, если пользователь отправляет их как есть).</param>
    public static ImageVramPlan Plan(ImageVramModel model, double availableMb, int width, int height, int multiple,
        IReadOnlyList<(int width, int height)> refs, int refLimit, bool reduceRefs = true)
    {
        var budget = availableMb * Headroom;
        var limits = new List<int> { refLimit };
        if (reduceRefs)
        {
            foreach (var l in new[] { 1536, MinAutoRefSide })
                if ((refLimit <= 0 || l < refLimit) && refs.Any(r => Math.Max(r.width, r.height) > l)) limits.Add(l);
        }

        IReadOnlyCollection<(int, int)> Sent(int limit) => refs.Select(r =>
        {
            var (w, h, _) = ImageInputPolicy.FitWithin(r.width, r.height, limit, multiple > 1 ? multiple : 1);
            return (w, h);
        }).ToList();

        foreach (var limit in limits)
        {
            var need = NeedMb(model, width, height, Sent(limit));
            if (need <= budget)
                return new ImageVramPlan(width, height, limit, need, availableMb, true, false, limit != refLimit);
        }

        // Выход уменьшается с теми же пропорциями; референсы — на самом скромном пределе
        var last = limits[limits.Count - 1];
        var sent = Sent(last);
        double lo = 0.25, hi = 1.0;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) / 2;
            var (w, h) = Scaled(width, height, mid, multiple);
            if (NeedMb(model, w, h, sent) <= budget) lo = mid;
            else hi = mid;
        }
        var (bw, bh) = Scaled(width, height, lo, multiple);
        // Выравнивание могло округлить вверх — шаг назад до помещающегося размера
        while (NeedMb(model, bw, bh, sent) > budget && (bw > multiple || bh > multiple))
            (bw, bh) = Scaled(bw, bh, Math.Max(0.1, 1 - (double)Math.Max(multiple, 8) / Math.Max(bw, bh)), multiple);
        var needBest = NeedMb(model, bw, bh, sent);
        return new ImageVramPlan(bw, bh, last, needBest, availableMb, needBest <= budget, true, last != refLimit);
    }

    private static (int w, int h) Scaled(int width, int height, double k, int multiple)
    {
        var m = Math.Max(1, multiple);
        return (Math.Max(m, (int)Math.Floor(width * k / m) * m), Math.Max(m, (int)Math.Floor(height * k / m) * m));
    }

    /// <summary>
    /// Сколько видеопамяти достанется генератору: свободное сейчас, плюс то, что освободится до генерации
    /// (llama-server при общей видеопамяти, выгружаемые веса самого генератора), минус контекст CUDA нового процесса.
    /// Бюджет --max-vram в ГиБ, если задан числом, ограничивает сверху.
    /// </summary>
    /// <param name="freeBytes">Свободно на карте сейчас.</param>
    /// <param name="releasedBytes">Освободится перед генерацией (остановленный llama-server).</param>
    /// <param name="serverBytes">Занято работающим sd-server; null — генератор не запущен.</param>
    public static double AvailableMb(long freeBytes, long releasedBytes, long? serverBytes, string? maxVram)
    {
        const double contextMb = 600; // контекст CUDA и постоянные буферы sd-server: часть «current runtime» в его журнале
        var free = (freeBytes + Math.Max(0, releasedBytes)) / (double)(1 << 20);
        var mb = serverBytes is { } own ? free + Math.Max(0, own / (double)(1 << 20) - contextMb) : free - contextMb;
        if (ParseBudgetGb(maxVram) is { } gb) mb = Math.Min(mb, gb * 1024);
        return Math.Max(0, mb);
    }

    /// <summary>«6.8» или «cuda0=6.8» → 6.8; отрицательные (резерв) и пустые — null.</summary>
    public static double? ParseBudgetGb(string? maxVram)
    {
        if (string.IsNullOrWhiteSpace(maxVram)) return null;
        var v = maxVram!.Trim();
        // «6,8» — десятичная запятая; список устройств — только с «=»
        var first = v.Contains("=") ? v.Split(',')[0] : v.Replace(',', '.');
        var eq = first.IndexOf('=');
        var value = eq >= 0 ? first.Substring(eq + 1) : first;
        return double.TryParse(value.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) && gb > 0 ? gb : null;
    }
}
