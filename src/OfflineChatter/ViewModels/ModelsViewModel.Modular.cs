using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Models;
using OfflineChatter.Core.Text;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class BundleOption : ObservableObject
{
    public BundleOption(HfFile file, Action refresh) { File = file; _refresh = refresh; }
    private readonly Action _refresh;
    public HfFile File { get; }
    public string Label
    {
        get
        {
            var name = System.IO.Path.GetFileName(File.Path).ToLowerInvariant();
            var vector = name.Contains("cvec") || name.Contains("refusal-direction");
            var role = vector ? L.Get("Catalog_Vector") : L.Get("Runner_DrafterPath") + " · " +
                (name.Contains("dfly") ? "DFly" : name.Contains("dspark") ? "DSpark" : name.Contains("dflash") ? "DFlash" : "MTP");
            return role + " · " + Units.FormatBytes(File.Size);
        }
    }
    [ObservableProperty] private bool _include;
    partial void OnIncludeChanged(bool value) => _refresh();
}

public sealed partial class ModelsViewModel
{
    public EngineFamily[] Engines { get; } = { EngineFamily.Llama, EngineFamily.Tundra, EngineFamily.Strata };
    [ObservableProperty] private EngineFamily _searchEngine;
    [ObservableProperty] private ModularChoice[] _shapes = Array.Empty<ModularChoice>();
    [ObservableProperty] private ModularChoice? _selectedShape;
    [ObservableProperty] private BundleOption[] _bundleOptions = Array.Empty<BundleOption>();
    [ObservableProperty] private string? _localWarning;
    private ModularBundle? _bundle;
    private string? _lastEngine;
    private bool _changingEngine;
    public bool IsCatalog => SearchEngine != EngineFamily.Llama;
    public string? CatalogHint => IsCatalog ? L.Get("Catalog_" + SearchEngine) : null;
    public string? BundleSummary
    {
        get
        {
            if (_bundle == null || SelectedQuant == null) return null;
            var files = SelectedQuant.Group.Files.Concat(Companions()).ToList();
            if (IncludeMmproj && _files?.PreferredMmproj is { } mm) files.Add(mm);
            return L.F("Catalog_Total", files.Count, Units.FormatBytes(files.Sum(f => f.Size)));
        }
    }
    public string? BundleDetails => _bundle == null || SelectedQuant == null ? null :
        string.Join(Environment.NewLine, SelectedQuant.Group.Files.Concat(_bundle.Required).Select(f => f.Path));

    private IEnumerable<HfFile> Companions() => (_bundle?.Required ?? Array.Empty<HfFile>())
        .Concat(BundleOptions.Where(o => o.Include).Select(o => o.File));

    private void RefreshBundle() => OnPropertyChanged(nameof(BundleSummary));
    partial void OnIncludeMmprojChanged(bool value) => RefreshBundle();
    partial void OnSelectedQuantChanged(QuantItem? value)
    {
        BundleOptions = value == null || _bundle == null ? Array.Empty<BundleOption>() :
            _bundle.Extras(value.Group).Select(f => new BundleOption(f, RefreshBundle)).ToArray();
        OnPropertyChanged(nameof(BundleDetails));
        RefreshBundle();
    }

    private void UseEngine(EngineInstall? engine)
    {
        _changingEngine = true;
        SearchEngine = engine?.Manifest.Family ?? EngineFamily.Llama;
        if (SearchEngine == EngineFamily.Strata)
            SelectedShape = Shapes.FirstOrDefault(x => x.Id == engine?.Manifest.Shape) ?? Shapes.FirstOrDefault();
        _changingEngine = false;
        _lastEngine = engine?.Id;
    }

    [RelayCommand]
    private void FindCompatible()
    {
        SearchText = "";
        UseEngine(_s.Engine.Registry.Active);
        SelectedTabIndex = 1;
        _ = SearchAsync();
    }

    partial void OnSearchEngineChanged(EngineFamily value)
    {
        OnPropertyChanged(nameof(IsCatalog));
        OnPropertyChanged(nameof(CatalogHint));
        var changing = _changingEngine;
        _changingEngine = true;
        if (IsCatalog) SearchTask = HfTask.Chat;
        Shapes = new[] { new ModularChoice("", L.Get("Catalog_All")) }
            .Concat(ModularCatalog.Models.Where(m => m.Engine == value).Select(m => new ModularChoice(m.Shape,
                m.Title)).Distinct()).ToArray();
        SelectedShape = Shapes[0];
        _changingEngine = changing;
        if (!changing) _ = SearchAsync();
    }

    partial void OnSelectedShapeChanged(ModularChoice? value)
    {
        if (!_changingEngine && value != null) _ = SearchAsync();
    }

    private void ShowCatalog()
    {
        foreach (var m in ModularCatalog.Models.Where(m => m.Engine == SearchEngine && m.Matches(SearchText)
            && (string.IsNullOrEmpty(SelectedShape?.Id) || m.Shape == SelectedShape!.Id)))
            Results.Add(new HfModelSummary(m.Repo, 0, 0, null, null, false, null, null, m.Title, null));
        if (Results.Count == 0) SearchError = L.Get("Catalog_Empty");
        if (Results.Count == 1 && !_s.Settings.Current.Network.OfflineMode) SelectedResult = Results[0];
    }
}
