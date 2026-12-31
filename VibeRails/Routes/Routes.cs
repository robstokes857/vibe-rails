using TokenSaver;

namespace VibeRails.Routes;

public static class RouteExtensions
{
    public static void MapApiEndpoints(this WebApplication app, string launchDirectory)
    {
        // Read, not re-derived. Two route groups and the DI registration all gate on this same
        // answer, and computing it per call site is how they eventually disagree about what this
        // process is — MapRegisterServices resolves it from the argv it was handed, which is not
        // the array Environment.GetCommandLineArgs returns.
        var isActiveRootBackend =
            app.Services.GetRequiredService<ProcessRole>().IsActiveRootBackend;

        AuthRoutes.Map(app);  // Must be first - no auth required for this endpoint
        ProjectRoutes.Map(app, launchDirectory);
        // Host filesystem browsing is a root-dashboard capability. Do not expose it from the
        // short-lived backend process attached to every terminal tab or `vb --env` session.
        if (isActiveRootBackend)
            FileSystemRoutes.Map(app, launchDirectory);


        RetiredLaunchRoutes.Map(app);
        LlmPickerRoutes.Map(app, isActiveRootBackend);

        PythonScriptRoutes.Map(app, isActiveRootBackend);

        CliLaunchRoutes.Map(app, launchDirectory);
        SessionRoutes.Map(app);
        ChatHistoryRoutes.Map(app);
        if (isActiveRootBackend) SessionReplayRoutes.Map(app);
        if (isActiveRootBackend) SessionSharingRoutes.Map(app);
        if (isActiveRootBackend) SessionHandoffRoutes.Map(app);
        // Review requests before a commit (VB-50): dashboard-only, reads the project's staged index.
        if (isActiveRootBackend) ReviewRequestRoutes.Map(app);
        // Reviews requested of this account (VB-50 slice D): the hosted inbox, reject, and the signing popup.
        if (isActiveRootBackend) ReviewInboxRoutes.Map(app);
        LlmProxyRoutes.Map(app);
        LlmAnthropicProxyRoutes.Map(app);
        LlmZaiProxyRoutes.Map(app);
        LlmXaiProxyRoutes.Map(app);
        LlmCliChatProxyRoutes.Map(app);
        TokenSaverPauseRoutes.Map(app);
        AgentSessionControlRoutes.Map(app);
        TokenSavingsRoutes.Map(app);
        CompressionRoutes.Map(app);
        TerminalRoutes.Map(app, launchDirectory);
        TerminalTabsRoutes.Map(app);
        if (isActiveRootBackend) AgentToolRoutes.Map(app);
        SandboxRoutes.Map(app, launchDirectory);
        AgentRoutes.Map(app);
        RulesRoutes.Map(app);
        HookRoutes.Map(app, isActiveRootBackend ? launchDirectory : null);
        if (isActiveRootBackend)
            CodeGraphRoutes.Map(app);

        UpdateRoutes.Map(app);
        AppSettingsRoutes.Map(app, isActiveRootBackend);
        if (isActiveRootBackend)
            RemoteAccountLinkRoutes.Map(app);
        // The account's hosted plan (Pro features), read for the dashboard only.
        if (isActiveRootBackend)
            AccountEntitlementRoutes.Map(app);
        if (isActiveRootBackend)
            SigningKeyRoutes.Map(app);
        // Decoy credentials status for Settings (VIBE-399); dashboard only.
        if (isActiveRootBackend)
            DecoyRoutes.Map(app);
        // Tool checks and installers run from the dashboard only, never a tab child.
        if (isActiveRootBackend)
            SetupRoutes.Map(app);
        HttpRelayRoutes.Map(app);
        // Smaller complete backups (coverage endpoint). The one-shot full-database export
        // and its Settings button are gone; session uploads stay on SessionDataExportService.
        if (isActiveRootBackend)
            DataExportRoutes.Map(app);
        if (isActiveRootBackend)
            InternalToolsRoutes.Map(app);
        // Kanban board: dashboard-only surface, and its launch endpoint needs the in-process tab host.
        if (isActiveRootBackend)
            BoardRoutes.Map(app);
        if (isActiveRootBackend) PinRoutes.Map(app);
        if (isActiveRootBackend) { LaunchRoutes.Map(app); BoardLaunchRoutes.Map(app); }
        PushRoutes.Map(app);
        LifecycleRoutes.Map(app);
        app.Services.GetRequiredService<AppEventWebSocketHandler>().MapWebSocket(app);
        BertRoutes.Map(app);
        SearchRoutes.Map(app);
    }
}
