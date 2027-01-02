using System.Diagnostics;
using AgentGovernance.Audit;
using AgentGovernance.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Core.Events;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Objectives;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Serve;

/// <summary>
/// Owns the whole lifetime of a <c>fuseraft serve</c> daemon: builds the orchestrator once,
/// starts the MCP (HTTP) and attach (Unix socket) front doors, runs the single-task-at-a-time
/// worker loop that <em>is</em> the idle mode, and tears everything down on Ctrl+C.
///
/// <para>
/// One daemon = one working directory = one orchestration config = one shared orchestrator
/// instance, reused across every dispatched task (rebuilding it per task would respawn every
/// configured MCP server's child process and reset the governance kernel's circuit
/// breaker/SLO/audit state — see <c>OrchestratorBuilder.BuildAsync</c>'s doc comment). Tasks are
/// processed one at a time via <see cref="ServeTaskQueue"/> because every fuseraft orchestrator
/// assumes one shared, mutable conversation history.
/// </para>
/// </summary>
public sealed class ServeHost(
    ILoggerFactory loggerFactory,
    PluginRegistry pluginRegistry,
    ISessionStore sessionStore,
    string configPath,
    ServeHttpOptions httpOptions,
    string? socketPathOverride,
    bool unattendedAllow,
    IReadOnlyList<string> autoObjectiveIds,
    ServeA2AOptions? a2aOptions = null,
    TimeSpan? reconnectGrace = null)
{
    private const int AutoDispatchFailureThreshold = 3;

    // Dispatched tasks and A2A calls share the agents, the working directory and the
    // session-scoped state RebindSessionScopedState swaps, so only one runs at a time.
    private readonly SemaphoreSlim _runGate = new(1, 1);

    private readonly ILogger<ServeHost> _logger = loggerFactory.CreateLogger<ServeHost>();

    // Daemon-lifetime only, deliberately not persisted to the Objective/YAML schema — see
    // TryPickAutoDispatchTaskAsync's doc comment for why a failing task must stop being
    // auto-retried without being silently removed from RemainingTasks.
    private readonly Dictionary<(string ObjectiveId, string Task), int> _autoDispatchFailures = [];

    public async Task<int> RunAsync()
    {
        var projectSlug = FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory());
        var socketPath  = socketPathOverride ?? FuseraftPaths.DaemonSocketPath(projectSlug);
        var pidFilePath = FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalDaemonPidFile, projectSlug);
        var queuePath   = FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalDaemonQueueFile, projectSlug);

        AcquirePidFile(pidFilePath);

        OrchestratorBuildResult? built = null;
        WebApplication? mcpApp = null;
        WebApplication? a2aApp = null;
        ServeA2ACallers? a2aCallers = null;
        ServeSocketListener? socketListener = null;
        fuseraft.Cli.Telemetry.FuseraftTelemetry? telemetry = null;
        using var shutdownCts = new CancellationTokenSource();

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            AnsiConsole.MarkupLine("\n[dim]Shutting down...[/]");
            shutdownCts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        // A service manager stops the daemon with SIGTERM; shutting down the same way as Ctrl+C
        // leaves a running task marked as running, so the next start resumes it.
        using var onTerminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                if (!shutdownCts.IsCancellationRequested) AnsiConsole.MarkupLine("[dim]Shutting down...[/]");
                shutdownCts.Cancel();
            });

        try
        {
            var approvalService = new ServeHumanApprovalService(unattendedAllow) { Stopping = shutdownCts.Token };

            // hitlMode: true unconditionally — this is what wires the mutating-action approval
            // closures (shell/tool-action/file-write) into the sandboxed plugins at all (see
            // OrchestratorBuilder.ResolveSecurityConfig). Without it, plugins would run
            // completely ungated regardless of what ServeHumanApprovalService decides.
            // SessionRunner's own per-call `hitlMode` (the "pause after every turn" loop) is a
            // separate, coarser flag we deliberately always pass false for below — a dispatched
            // task should run straight through, not stop after every message waiting on a
            // "continue?" prompt nobody may be present to answer.
            built = await OrchestratorBuilder.BuildAsync(
                configPath, loggerFactory, pluginRegistry,
                humanApprovalService: approvalService,
                hitlMode: true);
            approvalService.EventEmitter = built.EventEmitter;

            // One telemetry instance for the daemon's whole lifetime, exactly like the
            // orchestrator itself — OTel's exporters are meant to live for a process's duration,
            // not be spun up and torn down per dispatched task, and every counter/histogram call
            // already tags itself with the current session ID at the call site.
            telemetry = fuseraft.Cli.Telemetry.FuseraftTelemetry.Create(built.Config.Telemetry, built.Config.Name);

            var queue = new ServeTaskQueue();
            var objectiveManager = new ObjectiveManager(new ObjectiveStore(FuseraftPaths.LocalObjectives));

            socketListener = new ServeSocketListener(socketPath, queue, approvalService,
                loggerFactory.CreateLogger<ServeSocketListener>(), reconnectGrace);
            // Before anything can dispatch, so restored tasks keep their place ahead of new ones.
            var restored = new ServeQueueJournal(queuePath, queue, socketListener.Clients, _logger).Restore();

            mcpApp = ServeHttpHost.Build(httpOptions, queue, socketListener.HandleStreamAsync);
            await mcpApp.StartAsync(shutdownCts.Token);
            // The web host stops itself on SIGTERM too; the daemon shuts down with it rather than serving on without it.
            mcpApp.Lifetime.ApplicationStopping.Register(shutdownCts.Cancel);
            var boundPort = new Uri(mcpApp.Urls.First()).Port;

            string[] a2aUrls = [];
            if (a2aOptions is { Isolation: { } isolation })
            {
                var agents = ServeA2AHost.SelectAgents(built.Config.Agents, a2aOptions.AgentNames);
                var tokens = a2aOptions.CreateTokens();
                var user   = UserConfigStore.Load().Config;
                var workspace = await ServeA2AWorkspace.CreateAsync(configPath,
                    OrchestratorConfigLoader.ApplyGlobalDefaults(OrchestratorConfigLoader.LoadConfig(configPath), user), user, Directory.GetCurrentDirectory());
                a2aCallers = await ServeA2ACallers.CreateAsync(workspace, isolation, tokens, [.. agents.Select(a => a.Name)],
                    Path.Combine(FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalState, projectSlug), "a2a-callers"), unattendedAllow, _logger,
                    notice => AnsiConsole.MarkupLine($"[dim]  {Markup.Escape(notice)}[/]"));
                a2aApp = ServeA2AHost.Build(a2aOptions, tokens, agents, a2aCallers);
                await a2aApp.StartAsync(shutdownCts.Token);
                var a2aPort = new Uri(a2aApp.Urls.First()).Port;
                a2aUrls = [.. agents.Select(a => ServeA2AHost.AgentUrl(a2aOptions, a.Name, a2aPort))];
            }
            else if (a2aOptions is not null)
            {
                var hosted = ServeA2AHost.SelectAgents(built.Config.Agents, a2aOptions.AgentNames)
                    .Select(cfg => (cfg, built.AgentFactory!.Create(cfg, built.Config.ContextBudget)))
                    .ToList();
                var buildResult = built;
                a2aApp = ServeA2AHost.Build(a2aOptions, hosted,
                    (agent, ct) => EnterA2ACallAsync(agent, buildResult, approvalService, ct));
                await a2aApp.StartAsync(shutdownCts.Token);
                var a2aPort = new Uri(a2aApp.Urls.First()).Port;
                a2aUrls = [.. hosted.Select(h => ServeA2AHost.AgentUrl(a2aOptions, h.cfg.Name, a2aPort))];
            }

            socketListener.Start(shutdownCts.Token);

            var httpAuth = ServeTokens.Describe(httpOptions.Token, httpOptions.TokensFile, ServeHttpHost.TokenVariable);
            AnsiConsole.MarkupLine($"[dim]fuseraft serve[/] — [bold]{Markup.Escape(built.Config.Name)}[/]");
            AnsiConsole.MarkupLine($"[dim]  MCP (dispatch_task/get_status/get_result) → {Markup.Escape(ServeHttpHost.LocalUrl(httpOptions, boundPort, webSocket: false, "/mcp"))}[/]");
            AnsiConsole.MarkupLine($"[dim]  Attach socket → {Markup.Escape(socketPath)}  (fuseraft attach)[/]");
            AnsiConsole.MarkupLine($"[dim]  Attach WebSocket → {Markup.Escape(ServeHttpHost.LocalUrl(httpOptions, boundPort, webSocket: true, ServeHttpHost.AttachPath))}  (fuseraft attach --url)[/]");
            AnsiConsole.MarkupLine($"[dim]  {(httpOptions.Secure ? "HTTPS" : "HTTP")} on {Markup.Escape(httpOptions.Bind)}, {Markup.Escape(httpAuth)} (--bind)[/]");
            if (httpOptions.Certificate is { } cert)
                AnsiConsole.MarkupLine($"[dim]  TLS certificate {Markup.Escape(cert.Subject)}, SHA-256 {ServeTls.Fingerprint(cert)}[/]");
            else if (!ServeA2AHost.IsLoopback(httpOptions.Bind) || a2aOptions is not null && !ServeA2AHost.IsLoopback(a2aOptions.Bind))
                AnsiConsole.MarkupLine("[yellow]  ⚠ Plain HTTP beyond loopback: the token and every task travel unencrypted. " +
                                       "Use --tls-cert, or put a TLS proxy in front.[/]");
            if (a2aOptions is null)
                AnsiConsole.MarkupLine("[dim]  A2A: off (--a2a)[/]");
            else
            {
                AnsiConsole.MarkupLine($"[dim]  A2A (RemoteAgent.Url) on {Markup.Escape(a2aOptions.Bind)}, " +
                    $"{Markup.Escape(ServeTokens.Describe(a2aOptions.Token, a2aOptions.TokensFile, ServeA2AHost.TokenVariable))}:[/]");
                foreach (var url in a2aUrls)
                    AnsiConsole.MarkupLine($"[dim]    → {Markup.Escape(url)}[/]");
                if (a2aCallers is not null)
                {
                    AnsiConsole.MarkupLine($"[dim]    Each caller in its own {a2aCallers.Runtime} container of {Markup.Escape(a2aCallers.Image)}, with its clone under {Markup.Escape(a2aCallers.Root)}[/]");
                    foreach (var rule in a2aCallers.Keys.Rules)
                        AnsiConsole.MarkupLine($"[dim]    {Markup.Escape(rule.Variable)} stays in this daemon, and goes only to {Markup.Escape(rule.Address.GetLeftPart(UriPartial.Path))}[/]");
                    if (a2aCallers.Keys.Plain.Count > 0)
                        AnsiConsole.MarkupLine($"[dim]    Callers' containers get, as they are: {Markup.Escape(string.Join(", ", a2aCallers.Keys.Plain))}[/]");
                }
            }
            AnsiConsole.MarkupLine($"[dim]  Unattended mutating actions: {(unattendedAllow ? "allowed" : "denied")} (--unattended-policy)[/]");
            AnsiConsole.MarkupLine(autoObjectiveIds.Count > 0
                ? $"[dim]  Auto-dispatch → {Markup.Escape(string.Join(", ", autoObjectiveIds))} (picks its own next task when idle)[/]"
                : "[dim]  Auto-dispatch: off (--auto-objective)[/]");
            if (restored > 0)
                AnsiConsole.MarkupLine($"[dim]  Restored {restored} unfinished task(s) from the last run ({Markup.Escape(queuePath)})[/]");
            AnsiConsole.MarkupLine(restored > 0 ? "[dim]  Ctrl+C to stop.[/]" : "[dim]  Idle — waiting for a task. Ctrl+C to stop.[/]");

            await WorkerLoopAsync(queue, built, approvalService, objectiveManager, telemetry, shutdownCts.Token);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;

            // Each teardown step is independent best-effort cleanup — one throwing (e.g. an MCP
            // server's child process refusing to terminate cleanly) must never skip the rest,
            // especially ReleasePidFile: skipping it leaks the pidfile and blocks every future
            // `fuseraft serve` invocation for this project.
            TryCleanup(() => socketListener?.Stop());
            // Stopping first fires ApplicationStopping, which ends attached WebSocket connections
            // instead of leaving shutdown to wait on them.
            if (mcpApp is not null)
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await TryCleanupAsync(() => mcpApp.StopAsync(stopTimeout.Token));
                await TryCleanupAsync(() => mcpApp.DisposeAsync().AsTask());
            }
            // The containers first: a call in one would otherwise hold the web host's shutdown until it ends.
            if (a2aCallers is not null) await TryCleanupAsync(() => a2aCallers.DisposeAsync().AsTask());
            if (a2aApp is not null) await TryCleanupAsync(() => a2aApp.DisposeAsync().AsTask());
            if (built is not null)
            {
                await TryCleanupAsync(() => built.McpManager.DisposeAsync().AsTask());
                if (built.AgentFactory is { } agents) await TryCleanupAsync(() => agents.DisposeAsync().AsTask());
                TryCleanup(built.GovernanceKernel.Dispose);
                TryCleanup(built.ChatClientFactory.Dispose);
            }
            TryCleanup(() => telemetry?.Dispose());
            ReleasePidFile(pidFilePath);
        }
    }

    private void TryCleanup(Action action)
    {
        try { action(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error during serve daemon shutdown"); }
    }

    private async Task TryCleanupAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error during serve daemon shutdown"); }
    }

    // -------------------------------------------------------------------------
    // Worker loop — one task at a time; blocking on an empty queue is the idle mode.
    // -------------------------------------------------------------------------

    private async Task WorkerLoopAsync(
        ServeTaskQueue queue,
        OrchestratorBuildResult built,
        ServeHumanApprovalService approvalService,
        ObjectiveManager objectiveManager,
        fuseraft.Cli.Telemetry.FuseraftTelemetry? telemetry,
        CancellationToken cancellationToken)
    {
        var modelIdByAgent = built.Config.Agents.ToDictionary(
            a => a.Name,
            a => string.IsNullOrWhiteSpace(a.Model.ModelId) ? "unknown" : a.Model.ModelId,
            StringComparer.OrdinalIgnoreCase);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var request = await NextRequestAsync(queue, built, approvalService, objectiveManager, cancellationToken);
                if (request is null) continue; // nothing to process this tick — see NextRequestAsync

                try
                {
                    await _runGate.WaitAsync(cancellationToken);
                    try { await ProcessTaskAsync(request, queue, built, approvalService, objectiveManager, telemetry, modelIdByAgent, cancellationToken); }
                    finally { _runGate.Release(); }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One task's unexpected failure must never take the daemon down — it stays
                    // idle and ready for the next dispatch.
                    _logger.LogError(ex, "Task {SessionId} failed unexpectedly", request.SessionId);
                    var record = queue.TryGet(request.SessionId);
                    if (record is not null)
                    {
                        record.Status = ServeTaskStatus.Failed;
                        record.Succeeded = false;
                        record.ErrorMessage = ex.Message;
                        record.CompletedAt = DateTimeOffset.UtcNow;
                        record.Done.TrySetResult(true);
                    }
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }

    /// <summary>
    /// Returns the next task to process, or <c>null</c> if this idle tick had nothing to do
    /// (either an auto-dispatch pick was just self-enqueued — it'll be picked up as an ordinary
    /// request on the very next tick — or picking/enqueueing it failed unexpectedly). Isolating
    /// this in its own method keeps that failure's try/catch from ever sharing a scope with
    /// <c>ProcessTaskAsync</c>'s — a corrupted objective file must never take the whole daemon
    /// down, but it also must never be confused for a specific task's failure, since no task was
    /// ever picked or dispatched.
    /// </summary>
    private async Task<ServeTaskRequest?> NextRequestAsync(
        ServeTaskQueue queue,
        OrchestratorBuildResult built,
        ServeHumanApprovalService approvalService,
        ObjectiveManager objectiveManager,
        CancellationToken cancellationToken)
    {
        if (queue.Reader.TryRead(out var request))
            return request;

        try
        {
            // Queue's empty right now — see if there's auto-dispatch work to self-enqueue before
            // falling through to the real blocking wait. This is the daemon's own initiative: it
            // becomes an ordinary queued request from here on, so every existing mechanism
            // (broadcast, queue position, get_status/get_result, checkpointing) applies to it
            // with zero special-casing below.
            var picked = autoObjectiveIds.Count > 0
                ? await TryPickAutoDispatchTaskAsync(objectiveManager, cancellationToken)
                : null;

            if (picked is { } p)
            {
                var sessionId = queue.Enqueue(p.Task, p.ObjectiveId);
                approvalService.BroadcastEvent(new
                {
                    type = "auto_dispatched",
                    sessionId,
                    objectiveId = p.ObjectiveId,
                    task = p.Task,
                });
                _ = (built.EventEmitter?.EmitAsync(EventTypes.AutoDispatch,
                    payload: new { session = sessionId, objective = p.ObjectiveId }) ?? Task.CompletedTask);
                return null;
            }

            return await queue.Reader.ReadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Used to run outside any try/catch here and would take the whole daemon down,
            // contradicting WorkerLoopAsync's own "one task's failure must never take the daemon
            // down" guarantee. Log and retry on the next idle tick.
            _logger.LogError(ex, "Auto-dispatch pick failed unexpectedly");
            return null;
        }
    }

    /// <summary>
    /// Picks the first <c>RemainingTasks</c> entry, across the configured auto-objectives in
    /// order, that hasn't hit <see cref="AutoDispatchFailureThreshold"/> consecutive failures.
    /// Without this, a task that keeps failing would sit right back in <c>RemainingTasks</c>
    /// after every attempt (see <c>ProcessTaskAsync</c>'s <c>LinkTaskAsync(completed: false, ...)</c>
    /// call) and get immediately re-picked on the next idle tick forever. The failed task stays
    /// visible in <c>RemainingTasks</c> either way — a human can inspect, fix, or explicitly
    /// re-dispatch it — this only stops the daemon from silently burning API calls retrying it
    /// unattended.
    /// </summary>
    private async Task<(string ObjectiveId, string Task)?> TryPickAutoDispatchTaskAsync(
        ObjectiveManager objectiveManager, CancellationToken cancellationToken)
    {
        foreach (var objectiveId in autoObjectiveIds)
        {
            var objective = await objectiveManager.GetAsync(objectiveId, cancellationToken);
            if (objective is null || objective.Status != "Active") continue;

            foreach (var task in objective.RemainingTasks)
            {
                if (_autoDispatchFailures.GetValueOrDefault((objectiveId, task)) < AutoDispatchFailureThreshold)
                    return (objectiveId, task);
            }
        }
        return null;
    }

    private async Task ProcessTaskAsync(
        ServeTaskRequest request,
        ServeTaskQueue queue,
        OrchestratorBuildResult built,
        ServeHumanApprovalService approvalService,
        ObjectiveManager objectiveManager,
        fuseraft.Cli.Telemetry.FuseraftTelemetry? telemetry,
        IReadOnlyDictionary<string, string> modelIdByAgent,
        CancellationToken cancellationToken)
    {
        var record = queue.TryGet(request.SessionId)!;
        queue.Start(record);

        // The session is this daemon's for the task: a `fuseraft run --resume` of it elsewhere is refused, and so is
        // this task while one runs. Taken before anything of the session is read or reconciled.
        using var lease = SessionLease.Acquire(request.SessionId, FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory()), "fuseraft serve");

        SessionCheckpoint checkpoint;
        if (request.Resume)
        {
            if (await LoadResumableAsync(record, cancellationToken) is not { } saved) return;
            checkpoint = saved;
        }
        else
        {
            if (!ScreenTask(request, record, built)) return;
            checkpoint = await StartSessionAsync(request, objectiveManager, cancellationToken);
        }

        await BindSessionAsync(built, request.SessionId, cancellationToken);
        built.Orchestrator.SetSessionId(request.SessionId);
        built.Compactor?.SetSessionId(request.SessionId);
        built.Orchestrator.SetStructuredTask(checkpoint.StructuredTask ?? TaskModel.FromGoal(request.Task));
        if (request.Resume)
        {
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(built.Orchestrator, checkpoint);
            approvalService.BroadcastEvent(new { type = "task_resumed", sessionId = request.SessionId, task = request.Task });
        }

        await RunSessionAsync(request, record, checkpoint, queue, built, approvalService, objectiveManager, telemetry, modelIdByAgent, cancellationToken);
    }

    /// <summary>
    /// The saved session of a task that was running when the daemon stopped. Null, with the task finished, when
    /// there's none to resume from, or it had in fact completed.
    /// </summary>
    private async Task<SessionCheckpoint?> LoadResumableAsync(ServeTaskRecord record, CancellationToken cancellationToken)
    {
        var saved = await sessionStore.LoadAsync(record.SessionId, cancellationToken);
        if (saved is { IsComplete: false }) return saved;

        var last = saved?.Messages.LastOrDefault();
        record.Succeeded          = saved is not null;
        record.ErrorMessage       = saved is null
            ? "The daemon restarted while this task ran, and its session wasn't saved (Checkpoint.Mode: memory?), so it " +
              "can't pick up where it left off. Dispatch it again."
            : null;
        record.TurnCount          = saved?.Messages.Count ?? 0;
        record.LastAgent          = last?.AgentName;
        record.LastMessageExcerpt = Truncate(last?.Content);
        record.Messages           = saved?.Messages;
        record.Status             = saved is null ? ServeTaskStatus.Failed : ServeTaskStatus.Completed;
        record.CompletedAt        = DateTimeOffset.UtcNow;
        record.Done.TrySetResult(true);
        return null;
    }

    /// <summary>False, with the task failed, when its text looks like a prompt injection.</summary>
    private static bool ScreenTask(ServeTaskRequest request, ServeTaskRecord record, OrchestratorBuildResult built)
    {
        // Screen dispatched task text for prompt injection exactly like RunCommand does for a
        // new session's task — relevant here specifically because `dispatch_task` is an
        // MCP-exposed entry point another, potentially adversarial agent can call, unlike a
        // human typing a task at their own REPL prompt.
        if (built.GovernanceKernel.InjectionDetector is { } detector)
        {
            var detection = detector.Detect(request.Task);
            if (detection.IsInjection && detection.ThreatLevel >= ThreatLevel.High)
            {
                built.GovernanceKernel.AuditEmitter.Emit(
                    GovernanceEventType.ToolCallBlocked,
                    agentId:   "did:fuseraft:task-input",
                    sessionId: request.SessionId,
                    data:      new Dictionary<string, object>
                    {
                        ["injection_type"] = detection.InjectionType.ToString(),
                        ["threat_level"]   = detection.ThreatLevel.ToString(),
                        ["confidence"]     = detection.Confidence,
                        ["input_hash"]     = detection.InputHash ?? string.Empty,
                    });

                record.Status       = ServeTaskStatus.Failed;
                record.Succeeded    = false;
                record.ErrorMessage = $"Task rejected: prompt injection detected ({detection.InjectionType}, confidence {detection.Confidence:P0}).";
                record.CompletedAt  = DateTimeOffset.UtcNow;
                record.Done.TrySetResult(true);
                return false;
            }
        }
        return true;
    }

    // What a task's agents started is the task's, however it ended: the next task mustn't inherit it.
    private async Task EndSessionAsync(OrchestratorBuildResult built, string sessionId)
    {
        try { await built.EndSessionAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not release session {SessionId}'s processes", sessionId); }
    }

    private async Task<SessionCheckpoint> StartSessionAsync(
        ServeTaskRequest request, ObjectiveManager objectiveManager, CancellationToken cancellationToken)
    {
        if (request.ObjectiveId is not null)
        {
            // addIfMissing: false — a task dispatched (by a human or an MCP caller) under an
            // objective ID it wasn't actually planned under must not silently expand that
            // objective's RemainingTasks; this call should only ever affirm/no-op on a task the
            // objective already knows about (e.g. one TryPickAutoDispatchTaskAsync picked).
            try { await objectiveManager.LinkTaskAsync(request.ObjectiveId, request.Task, completed: false, sessionId: request.SessionId, cancellationToken, addIfMissing: false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not link task start to objective {ObjectiveId}", request.ObjectiveId); }
        }

        var checkpoint = new SessionCheckpoint
        {
            SessionId        = request.SessionId,
            Task             = request.Task,
            ConfigPath       = configPath,
            WorkingDirectory = Directory.GetCurrentDirectory(),
        };

        // Seed save so this session shows up in `fuseraft sessions` even if the process is
        // killed before the first turn completes — mirrors RunCommand's own seed save. It's also
        // what a task interrupted by a restart resumes from.
        await sessionStore.SaveAsync(checkpoint, cancellationToken);
        return checkpoint;
    }

    private async Task RunSessionAsync(
        ServeTaskRequest request,
        ServeTaskRecord record,
        SessionCheckpoint checkpoint,
        ServeTaskQueue queue,
        OrchestratorBuildResult built,
        ServeHumanApprovalService approvalService,
        ObjectiveManager objectiveManager,
        fuseraft.Cli.Telemetry.FuseraftTelemetry? telemetry,
        IReadOnlyDictionary<string, string> modelIdByAgent,
        CancellationToken cancellationToken)
    {
        var runner = new SessionRunner(
            built.Orchestrator, built.Compactor, sessionStore, approvalService,
            built.EventEmitter, telemetry, modelIdByAgent,
            configPath: configPath,
            maxIterations: built.Config.MaxTurns,
            contextBudget: built.Config.ContextBudget,
            quiet: true);

        // Live progress broadcast to every attached connection, and approval scoped to this
        // task's own originator (if any) — added/removed per task, not once at startup, since
        // the same orchestrator instance is reused across every dispatched task for the daemon's
        // whole lifetime; leaving these attached would multiply on every subsequent task.
        void OnAgentStarting(string agent) =>
            approvalService.BroadcastEvent(new { type = "agent_starting", agent });
        void OnToolCalling(string agent, string tool, string? argsSummary) =>
            approvalService.BroadcastEvent(new { type = "tool_calling", agent, tool, argsSummary });
        void OnTokenBudgetWarning(string agent, int inputTokens, int warnThreshold) =>
            approvalService.BroadcastEvent(new { type = "token_budget_warning", agent, inputTokens, warnThreshold });

        built.Orchestrator.AgentStarting      += OnAgentStarting;
        built.Orchestrator.ToolCalling        += OnToolCalling;
        built.Orchestrator.TokenBudgetWarning += OnTokenBudgetWarning;
        approvalService.SetCurrentTaskOrigin(request.OriginSink);

        SessionResult result;
        try
        {
            // hitlMode: false — see the comment on hitlMode in RunAsync above. A dispatched task
            // runs straight through; mutating actions are still gated via ServeHumanApprovalService
            // regardless of this flag.
            result = await runner.RunAsync(request.Task, checkpoint, hitlMode: false, showTools: false, cancellationToken);
        }
        catch (Exception ex)
        {
            result = new SessionResult(false, ex.Message, checkpoint.Messages, TimeSpan.Zero);
        }
        finally
        {
            approvalService.SetCurrentTaskOrigin(null);
            built.Orchestrator.AgentStarting      -= OnAgentStarting;
            built.Orchestrator.ToolCalling        -= OnToolCalling;
            built.Orchestrator.TokenBudgetWarning -= OnTokenBudgetWarning;
            // Before its result is reported, so a caller that dispatches again on it finds the last task's processes gone.
            await EndSessionAsync(built, request.SessionId);
        }

        // Stopped by the daemon shutting down, not finished: the journal still has it as running,
        // so the next start resumes it from its saved session.
        if (cancellationToken.IsCancellationRequested) return;

        var last = result.Messages.LastOrDefault();
        record.TurnCount          = result.Messages.Count;
        record.LastAgent          = last?.AgentName;
        record.LastMessageExcerpt = Truncate(last?.Content);
        record.Messages           = result.Messages;
        record.Succeeded          = result.Succeeded;
        record.ErrorMessage       = result.ErrorMessage;
        record.Status             = result.Succeeded ? ServeTaskStatus.Completed : ServeTaskStatus.Failed;
        record.CompletedAt        = DateTimeOffset.UtcNow;

        if (result.Succeeded)
        {
            checkpoint.IsComplete = true;
            try
            {
                await sessionStore.SaveAsync(checkpoint, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The task itself already succeeded — record.Status/Succeeded above already
                // reflect that. A failure to persist the final checkpoint must not propagate out
                // of here: WorkerLoopAsync's catch-all would otherwise flip record.Status back to
                // Failed while record.Succeeded stayed true (an inconsistent result for
                // get_result to report) and skip the objective-completion bookkeeping and
                // failure-counter update below, letting --auto-objective retry a task that
                // actually succeeded forever.
                _logger.LogWarning(ex, "Could not persist final checkpoint for session {SessionId}", request.SessionId);
            }
        }

        if (request.ObjectiveId is not null)
        {
            try { await objectiveManager.LinkTaskAsync(request.ObjectiveId, request.Task, completed: result.Succeeded, sessionId: request.SessionId, CancellationToken.None, addIfMissing: false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not link task completion to objective {ObjectiveId}", request.ObjectiveId); }

            // Tracks whether the auto-dispatch picker should keep offering this task again —
            // see TryPickAutoDispatchTaskAsync. Applies regardless of dispatch origin: a task a
            // human explicitly ran under an objective ID is just as much "already tried and
            // failing" as one the daemon picked itself.
            var failureKey = (request.ObjectiveId, request.Task);
            if (result.Succeeded)
                _autoDispatchFailures.Remove(failureKey);
            else
                _autoDispatchFailures[failureKey] = _autoDispatchFailures.GetValueOrDefault(failureKey) + 1;
        }

        // Post-task skill curation — mirrors RunCommand's own
        // post-session steps exactly (best-effort, never fails the task). Without this, a
        // project with SkillCuration.Enabled: true gets skills curated after every `fuseraft
        // run` session but silently none after a `fuseraft serve`-dispatched task, with nothing
        // logged to indicate the feature is inactive on this path.
        if (built.SkillCurator is not null && result.Succeeded)
        {
            try
            {
                _ = (built.EventEmitter?.EmitAsync(EventTypes.SkillCurationStart,
                    payload: new { session = request.SessionId, source = "serve" }) ?? Task.CompletedTask);

                var curationResult = await built.SkillCurator.RunAsync(
                    checkpoint, result.Messages, CancellationToken.None, source: "serve");

                _ = (built.EventEmitter?.EmitAsync(EventTypes.SkillCurationComplete,
                    payload: new
                    {
                        session        = request.SessionId,
                        source         = "serve",
                        outcome        = curationResult.Outcome.ToString().ToLowerInvariant(),
                        slug           = curationResult.Slug,
                        path           = curationResult.Path,
                        turns_digested = curationResult.TurnsDigested,
                        failure_reason = curationResult.FailureReason,
                    }) ?? Task.CompletedTask);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skill curation failed for session {SessionId}", request.SessionId);
            }
        }

        record.Done.TrySetResult(true);
    }

    private static async Task BindSessionAsync(OrchestratorBuildResult built, string sessionId, CancellationToken cancellationToken)
    {
        if (built.ChangeTracker is not null)
            await built.ChangeTracker.SetSessionIdAsync(sessionId, cancellationToken);
        built.EventEmitter?.SetSessionId(sessionId);
        // Re-scopes SessionReadCache/ToolResultArtifactStore/SessionContextPlugin to this session —
        // they were all built once, bound to whatever sessionId (none) was in scope at daemon
        // startup, and would otherwise stay frozen there for every task the daemon ever runs.
        // See OrchestratorBuilder's RebindSessionScopedState doc comment.
        built.RebindSessionScopedState?.Invoke(sessionId);
    }

    // Each call gets its own session ID, so its tool calls aren't logged under the last task's.
    private async Task<IAsyncDisposable> EnterA2ACallAsync(
        string agent, OrchestratorBuildResult built, ServeHumanApprovalService approvalService, CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken);
        try
        {
            var sessionId = "a2a-" + Guid.NewGuid().ToString("N")[..8];
            var lease = SessionLease.Acquire(sessionId, FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory()), "fuseraft serve (A2A call)");
            try
            {
                await BindSessionAsync(built, sessionId, cancellationToken);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            approvalService.BroadcastEvent(new { type = "a2a_call", agent, sessionId });
            AnsiConsole.MarkupLine($"[dim]  A2A call → {Markup.Escape(agent)} ({sessionId})[/]");
            return new GateRelease(_runGate, lease, built.EndSessionAsync);
        }
        catch
        {
            _runGate.Release();
            throw;
        }
    }

    private sealed class GateRelease(SemaphoreSlim gate, IDisposable? lease = null, Func<Task>? endSession = null) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try { if (endSession is not null) await endSession(); }
            finally
            {
                lease?.Dispose();
                gate.Release();
            }
        }
    }

    private static string? Truncate(string? content) =>
        content is { Length: > 500 } ? content[..500] + "…" : content;

    // -------------------------------------------------------------------------
    // Single-instance guard
    // -------------------------------------------------------------------------

    internal static void AcquirePidFile(string pidFilePath)
    {
        var dir = Path.GetDirectoryName(pidFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // A pidfile naming this very process is left over from a crash of an earlier one that had the same pid,
        // as every start of a daemon that's PID 1 in a container does.
        if (File.Exists(pidFilePath) &&
            int.TryParse(File.ReadAllText(pidFilePath).Trim(), out var existingPid) &&
            existingPid != Environment.ProcessId &&
            IsProcessAlive(existingPid))
        {
            throw new InvalidOperationException(
                $"fuseraft serve is already running for this project (pid {existingPid}, pidfile {pidFilePath}). " +
                "Stop it first, or delete the pidfile if it's stale.");
        }

        File.WriteAllText(pidFilePath, Environment.ProcessId.ToString());
    }

    private static bool IsProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static void ReleasePidFile(string pidFilePath)
    {
        try { if (File.Exists(pidFilePath)) File.Delete(pidFilePath); }
        catch { /* best-effort */ }
    }
}
