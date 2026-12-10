using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Net;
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
    private CancellationTokenSource? _lmqLimitsRequest;
    private ChatGptPlanLimits? _lmqLimits;
    private string? _lmqLimitsError;

    [ObservableProperty] private bool _showChatGptLimits;
    [ObservableProperty] private bool _chatGptLimitsIncomplete = true;
    [ObservableProperty] private IReadOnlyList<ChatLimitIndicator> _chatGptLimitIndicators = Array.Empty<ChatLimitIndicator>();
    [ObservableProperty] private string _chatGptLimitsHint = L.Get("Chat_LimitsUnavailable");
    [ObservableProperty] private string _chatGptUsageLink = L.Get("Chat_LimitsOpenUsage");

    private ProviderConfig? LimitsProvider(string? modelRef)
    {
        if (modelRef?.StartsWith("provider:", StringComparison.Ordinal) != true) return null;
        var parts = modelRef!.Split(new[] { ':' }, 3);
        return _s.Providers.Find(parts[1]) is { Enabled: true } provider && (provider.IsChatGpt || provider.IsChatGptLmq)
            ? provider : null;
    }

    private void RefreshChatGptLimits()
    {
        var provider = LimitsProvider(SelectedModel?.Ref);
        ShowChatGptLimits = provider != null && Layout.Has(InspectorSection.Limits);
        if (!ShowChatGptLimits || provider == null) return;

        var limits = _chatGptLimits.TryGetValue(provider, out var reading) && reading.Session == provider.ChatGptSessionProtected
            ? reading.Limits : null;
        if (provider.IsChatGptLmq) limits = _lmqLimits;
        ChatGptLimitIndicators = new[]
        {
            new ChatLimitIndicator(L.Get("Chat_LimitsFiveHours"), limits?.FiveHourRemaining),
            new ChatLimitIndicator(L.Get("Chat_LimitsWeek"), limits?.WeeklyRemaining),
        };
        ChatGptLimitsIncomplete = limits?.FiveHourRemaining == null || limits.WeeklyRemaining == null;
        ChatGptLimitsHint = provider.IsChatGptLmq ? DescribeLmqLimits(provider, limits) : L.Get("Chat_LimitsUnavailable");
        ChatGptUsageLink = L.Get(provider.IsChatGptLmq ? "Providers_LmqOpenPanel" : "Chat_LimitsOpenUsage");
    }

    private string DescribeLmqLimits(ProviderConfig provider, ChatGptPlanLimits? limits)
    {
        if (_lmqLimitsError != null) return _lmqLimitsError;
        if (string.IsNullOrEmpty(provider.LmqAdminTokenProtected)) return L.Get("Chat_LimitsLmqSetup");
        if (!LmqQuotaClient.TryGetAdminRoot(provider.LmqAdminUrl ?? LmqQuotaClient.DefaultAdminUrl, out _))
            return L.Get("Providers_LmqAdminAddressInvalid");
        return L.Get(limits is { FiveHourRemaining: not null } or { WeeklyRemaining: not null }
            ? "Chat_LimitsLmqPartial" : "Chat_LimitsLmqUnavailable");
    }

    private void ChangeLimitsSelection()
    {
        _lmqLimitsRequest?.Cancel();
        _lmqLimits = null;
        _lmqLimitsError = null;
        RefreshChatGptLimits();
        _ = RefreshLmqLimitsAsync(LimitsProvider(SelectedModel?.Ref));
    }

    private async Task RefreshLmqLimitsAsync(ProviderConfig? provider)
    {
        if (!ShowChatGptLimits || provider is not { IsChatGptLmq: true }
            || !ReferenceEquals(provider, LimitsProvider(SelectedModel?.Ref))
            || string.IsNullOrEmpty(provider.LmqAdminTokenProtected)
            || !LmqQuotaClient.TryGetAdminRoot(provider.LmqAdminUrl ?? LmqQuotaClient.DefaultAdminUrl, out var root))
            return;

        _lmqLimitsRequest?.Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _lmqLimitsRequest = request;
        ChatGptPlanLimits? limits = null;
        string? error = null;
        try
        {
            // Selecting a model can also notify the layout. Only the latest refresh needs to send a request.
            await Task.Yield();
            request.Token.ThrowIfCancellationRequested();
            var token = Secrets.UnprotectOrEmpty(provider.LmqAdminTokenProtected);
            if (token.Length > 0)
                limits = await LmqQuotaClient.ReadAsync(_s.Http.WithRoute(root.IsLoopback ? string.Empty : provider.NetworkRoute, allowRedirects: false),
                    root, token, request.Token);
        }
        catch (Exception ex) when (ExpectedErrors.IsRemote(ex) || ex is ArgumentException or FormatException)
        {
            error = ex switch
            {
                OfflineModeException => L.Get("Net_Offline"),
                HttpStatusException status when (int)status.Status is 401 or 403 => L.Get("Chat_LimitsLmqUnauthorized"),
                _ => L.Get("Chat_LimitsLmqRequestFailed"),
            };
            if (!request.IsCancellationRequested)
                Log.Debug("Chat", "Cannot read LMQ quota: " + ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_lmqLimitsRequest, request))
            {
                _lmqLimitsRequest = null;
                _lmqLimits = request.IsCancellationRequested ? null : limits;
                _lmqLimitsError = error;
                RefreshChatGptLimits();
            }
        }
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
    private void OpenChatGptUsage()
    {
        var provider = LimitsProvider(SelectedModel?.Ref);
        if (provider is { IsChatGptLmq: true })
        {
            if (LmqQuotaClient.TryGetAdminRoot(provider.LmqAdminUrl ?? LmqQuotaClient.DefaultAdminUrl, out var root))
                EngineViewModel.OpenUrl(new Uri(root, "ui/").AbsoluteUri);
        }
        else EngineViewModel.OpenUrl(ChatGptAuth.UsageSettings);
    }
}
