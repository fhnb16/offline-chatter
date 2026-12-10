using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Storage;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed record ChatLimitIndicator(string Title, double? Remaining)
{
    public string Percent => Remaining is { } value ? L.F("Chat_LimitsPercent", value) : "—";
    public string Summary => L.F("Chat_LimitsSummary", Title, Remaining.HasValue ? Percent : L.Get("Chat_LimitsNoData"));
}

public sealed partial class ChatPageViewModel
{
    private readonly Dictionary<ProviderConfig, (string? Session, ChatGptPlanLimits Limits)> _chatGptLimits = new();

    [ObservableProperty] private bool _showChatGptLimits;
    [ObservableProperty] private bool _chatGptLimitsIncomplete = true;
    [ObservableProperty] private IReadOnlyList<ChatLimitIndicator> _chatGptLimitIndicators = Array.Empty<ChatLimitIndicator>();

    private ProviderConfig? ChatGptProvider(string? modelRef)
    {
        if (modelRef?.StartsWith("provider:", StringComparison.Ordinal) != true) return null;
        var parts = modelRef!.Split(new[] { ':' }, 3);
        return _s.Providers.Find(parts[1]) is { Enabled: true, IsChatGpt: true } provider ? provider : null;
    }

    private void RefreshChatGptLimits()
    {
        var provider = ChatGptProvider(SelectedModel?.Ref);
        ShowChatGptLimits = provider != null && Layout.Has(InspectorSection.Limits);
        if (!ShowChatGptLimits || provider == null) return;

        var limits = _chatGptLimits.TryGetValue(provider, out var reading) && reading.Session == provider.ChatGptSessionProtected
            ? reading.Limits : null;
        ChatGptLimitIndicators = new[]
        {
            new ChatLimitIndicator(L.Get("Chat_LimitsFiveHours"), limits?.FiveHourRemaining),
            new ChatLimitIndicator(L.Get("Chat_LimitsWeek"), limits?.WeeklyRemaining),
        };
        ChatGptLimitsIncomplete = limits?.FiveHourRemaining == null || limits.WeeklyRemaining == null;
    }

    private void ReportChatGptLimits(ProviderConfig provider, string signIn, ChatGptPlanLimits limits)
    {
        // A refresh preserves the ID token. A sign-out or a new sign-in invalidates in-flight readings.
        if (ChatGptAuth.Read(provider) is not { CanUsePlan: true } session || session.IdToken != signIn
            || !_s.Providers.Items.Contains(provider)) return;
        _chatGptLimits[provider] = (provider.ChatGptSessionProtected, limits);
        RefreshChatGptLimits();
    }

    [RelayCommand]
    private void OpenChatGptUsage() => EngineViewModel.OpenUrl(ChatGptAuth.UsageSettings);
}
