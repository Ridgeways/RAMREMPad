using System;

public sealed partial class TypingWindow
{
    // Both automatic routes and live suggestions may share a listener, but
    // each holds its own reference and failure state.
    private sealed class BackgroundLocalRoute(bool sentenceMode)
    {
        internal readonly bool SentenceMode = sentenceMode;
        internal TrialCloudDecoder Decoder;
        internal LocalServiceLaunch Launch;
        internal SharedLocalService Service;
        internal bool Failed;
    }
    private readonly BackgroundLocalRoute batchLocal = new(false), sentenceLocal = new(true);
    private TrialCloudDecoder autoLocalDecoder => batchLocal.Decoder;
    private LocalServiceLaunch autoLocalLaunch => batchLocal.Launch;
    private SharedLocalService autoLocalService => batchLocal.Service;
    private SharedLocalService sentenceLocalService => sentenceLocal.Service;
    private bool autoLocalServiceFailed => batchLocal.Failed;
    private bool sentenceLocalServiceFailed => sentenceLocal.Failed;
    private bool autoLocalEventsAttached;

    private void SetAutoLocalService(TrialCloudDecoder auto, LocalServiceLaunch launch, bool sentenceMode = false)
    {
        var route = sentenceMode ? sentenceLocal : batchLocal;
        if (auto?.IsLoopback != true) auto = null;
        if (auto == null || launch is not { Enabled: true } ||
            !SameCloudEndpoint(launch.Endpoint, auto.Endpoint.AbsoluteUri)) launch = null;

        bool retain = auto != null && route.Decoder?.Endpoint == auto.Endpoint &&
            route.Launch == launch && route.Service != null && route.Service.OwnedProcess is not { HasExited: true };
        route.Decoder = auto;
        route.Launch = launch;
        route.Failed = false;
        if (retain) return;
        ReleaseAutoLocalService(route);
        if (auto == null || Disposing || IsDisposed) return;
        if (!autoLocalEventsAttached)
        {
            Shown += (_, _) => { AcquireAutoLocalService(batchLocal); AcquireAutoLocalService(sentenceLocal); };
            Disposed += (_, _) => { ReleaseAutoLocalService(batchLocal); ReleaseAutoLocalService(sentenceLocal); };
            autoLocalEventsAttached = true;
        }
        if (Visible) AcquireAutoLocalService(route);
    }

    private static void ReleaseAutoLocalService(BackgroundLocalRoute route)
    {
        var service = route.Service;
        route.Service = null;
        service?.Release();
    }

    private void FailAutoLocalService(BackgroundLocalRoute route, string message)
    {
        ReleaseAutoLocalService(route);
        route.Failed = true;
        if (Disposing || IsDisposed) return;
        CancelDraftReviewRequests(automatic: true, sentenceMode: route.SentenceMode);
        SetDraftCloudStatus(message, route.SentenceMode ? "自动改句暂停" : "自动校对暂停");
    }

    private async void AcquireAutoLocalService(BackgroundLocalRoute route, bool reuseOnly = false)
    {
        if (route.Decoder == null || route.Service != null || route.Failed || Disposing || IsDisposed) return;
        var service = SharedLocalService.Acquire(route.Decoder, reuseOnly ? null : route.Launch, out _);
        if (service == null) return;
        route.Service = service;
        try
        {
            await service.Ready;
            // A separately started server stays entirely under its owner's control.
            if (route.Service == service && service.OwnedProcess == null) ReleaseAutoLocalService(route);
        }
        catch (OperationCanceledException)
        {
            if (route.Service == service) FailAutoLocalService(route, "本地模型启动超时，请重新开启对应功能。");
        }
        catch (InvalidOperationException error)
        {
            if (route.Service == service) FailAutoLocalService(route, error.Message);
        }
    }

    private bool AutoLocalServiceReady() => BackgroundServiceReady(batchLocal);
    private bool SentenceLocalServiceReady() => BackgroundServiceReady(sentenceLocal);

    private bool BackgroundServiceReady(BackgroundLocalRoute route)
    {
        if (route.Decoder == null) return true;
        if (!Visible || route.Failed) return false;
        // Another window may have started a service after this route was set.
        if (route.Service == null) AcquireAutoLocalService(route, reuseOnly: true);
        if (route.Service == null) return !route.Failed;
        if (!route.Service.Ready.IsCompletedSuccessfully) return false;
        if (route.Service.OwnedProcess is not { HasExited: true }) return true;
        FailAutoLocalService(route, "本地模型服务已停止，请重新开启对应功能。");
        return false;
    }
}
