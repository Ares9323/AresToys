using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using AresToys.Core.Pipeline;
using AresToys.Pipeline.Registry;

namespace AresToys.Pipeline;

public sealed class PipelineExecutor
{
    private readonly IPipelineTaskRegistry? _registry;
    private readonly ILogger<PipelineExecutor> _logger;

    public PipelineExecutor()
    {
        _registry = null;
        _logger = NullLogger<PipelineExecutor>.Instance;
    }

    public PipelineExecutor(ILogger<PipelineExecutor> logger)
    {
        _registry = null;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Resolves the notifier for the fan-out summary toast when it is needed, not at
    /// construction: the notifier's own dependencies (editor launcher and so on) must not become
    /// dependencies of the executor singleton.</summary>
    private readonly IServiceProvider? _services;

    public PipelineExecutor(IPipelineTaskRegistry registry, ILogger<PipelineExecutor> logger, IServiceProvider? services = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _services = services;
    }

    public async Task RunAsync(
        IReadOnlyList<IPipelineTask> tasks,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(context);

        _logger.LogInformation("Pipeline starting ({Count} steps)", tasks.Count);
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        for (var index = 0; index < tasks.Count; index++)
        {
            if (context.Aborted)
            {
                _logger.LogInformation("Pipeline aborted at step {Index} ({Why})", index, context.AbortReason ?? "no reason");
                break;
            }
            cancellationToken.ThrowIfCancellationRequested();

            var task = tasks[index];
            _logger.LogInformation("→ Step {Index}/{Total}: {TaskId}", index + 1, tasks.Count, task.Id);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await task.ExecuteAsync(context, config: null, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                _logger.LogInformation("✓ Step {Index} {TaskId} done in {Ms} ms", index + 1, task.Id, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogError(ex, "✗ Step {Index} {TaskId} threw after {Ms} ms", index + 1, task.Id, sw.ElapsedMilliseconds);
                throw;
            }
        }
        totalSw.Stop();
        _logger.LogInformation("Pipeline done in {Ms} ms", totalSw.ElapsedMilliseconds);
    }

    public async Task RunAsync(
        PipelineProfile profile,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(context);
        if (_registry is null)
            throw new InvalidOperationException("Profile-based RunAsync requires a registry; construct PipelineExecutor with one.");

        _logger.LogInformation("Workflow '{Profile}' starting ({Count} steps)", profile.Id, profile.Steps.Count);
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        var ran = await RunStepsAsync(profile, context, 0, cancellationToken).ConfigureAwait(false);
        totalSw.Stop();
        _logger.LogInformation("Workflow '{Profile}' done — {Ran} step(s) ran in {Ms} ms",
            profile.Id, ran, totalSw.ElapsedMilliseconds);
    }

    /// <summary>Run the profile's steps from <paramref name="startIndex"/> to the end. A step that
    /// leaves <see cref="PipelineBagKeys.SplitParts"/> in the bag ends this pass: the rest of the
    /// steps run once per part instead, each on the bag as it was after that step with the part's
    /// entries laid over it. Returns how many steps ran.</summary>
    private async Task<int> RunStepsAsync(PipelineProfile profile, PipelineContext context, int startIndex, CancellationToken cancellationToken)
    {
        var ran = 0;
        for (var index = startIndex; index < profile.Steps.Count; index++)
        {
            if (context.Aborted)
            {
                _logger.LogInformation("Workflow '{Profile}' aborted at step {Index}: {Why}",
                    profile.Id, index, context.AbortReason ?? "no reason");
                break;
            }
            if (context.Bag.ContainsKey(PipelineBagKeys.SkipSplitPart))
            {
                _logger.LogInformation("Workflow '{Profile}': part dropped at step {Index}", profile.Id, index + 1);
                break;
            }
            cancellationToken.ThrowIfCancellationRequested();

            var step = profile.Steps[index];
            if (!step.Enabled)
            {
                _logger.LogDebug("Workflow '{Profile}' step {Index} ({TaskId}) skipped (disabled)",
                    profile.Id, index, step.TaskId);
                continue;
            }

            // Repeat task — special-cased: instead of executing it as a regular step, capture
            // every step between this one and the matching End Repeat (or end-of-workflow when
            // no End is present) and re-execute that block N times. The outer loop resumes at
            // the index AFTER the End Repeat — anything past the End runs normally, once per
            // workflow execution.
            if (string.Equals(step.TaskId, RepeatTaskId, StringComparison.Ordinal))
            {
                var (executed, resumeIndex) = await RunRepeatBlockAsync(profile, context, index, cancellationToken).ConfigureAwait(false);
                ran += executed;
                index = resumeIndex - 1; // -1 because the for-loop's ++ will land us on resumeIndex
                continue;
            }

            // Orphan End Repeat (no preceding Repeat opened a scope) — runtime no-op. The
            // editor's indent walker also clamps the visual depth to 0 and flags the step with
            // a warning banner so the user sees the inconsistency.
            if (string.Equals(step.TaskId, EndRepeatTaskId, StringComparison.Ordinal))
            {
                _logger.LogDebug("Workflow '{Profile}' step {Index}: orphan End Repeat — skipping", profile.Id, index + 1);
                continue;
            }

            var task = _registry!.Resolve(step.TaskId);
            if (task is null)
            {
                _logger.LogWarning("Workflow '{Profile}' step {Index}: task {TaskId} not registered, skipping",
                    profile.Id, index, step.TaskId);
                if (step.AbortOnError) context.Abort($"task {step.TaskId} not registered");
                continue;
            }

            ran++;
            _logger.LogInformation("→ '{Profile}' step {Index}: {TaskId}", profile.Id, index + 1, task.Id);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await task.ExecuteAsync(context, step.Config, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                _logger.LogInformation("✓ '{Profile}' step {Index} {TaskId} done in {Ms} ms",
                    profile.Id, index + 1, task.Id, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogError(ex, "✗ '{Profile}' step {Index} ({TaskId}) threw after {Ms} ms",
                    profile.Id, index + 1, task.Id, sw.ElapsedMilliseconds);
                if (step.AbortOnError) context.Abort($"task {task.Id} threw: {ex.Message}");
            }

            if (context.Bag.Remove(PipelineBagKeys.SplitParts, out var partsObject)
                && partsObject is IReadOnlyList<IReadOnlyDictionary<string, object>> { Count: > 0 } parts
                && !context.Aborted)
            {
                ran += await RunTailPerPartAsync(profile, context, index + 1, parts, cancellationToken).ConfigureAwait(false);
                break;
            }
        }
        return ran;
    }

    /// <summary>Fan-out: run the steps after <paramref name="tailStart"/> once per part. Every pass
    /// starts from the same base bag (the one the splitting step left) with the part's entries laid
    /// over it, so nothing a pass writes (a saved path, an item id) leaks into the next. A step that
    /// sets <see cref="PipelineBagKeys.SkipSplitPart"/> drops only its own part; an abort (a failing
    /// step) stops the remaining parts. Notifications asked for during the passes are collected in
    /// <see cref="PipelineBagKeys.SplitNotices"/> and shown as one summary toast at the end.</summary>
    private async Task<int> RunTailPerPartAsync(PipelineProfile profile, PipelineContext context, int tailStart,
        IReadOnlyList<IReadOnlyDictionary<string, object>> parts, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Workflow '{Profile}': running steps {Start}..{End} once for each of {Count} parts",
            profile.Id, tailStart + 1, profile.Steps.Count, parts.Count);
        var notices = new List<IReadOnlyDictionary<string, object>>();
        var baseBag = new Dictionary<string, object>(context.Bag, StringComparer.Ordinal)
        {
            [PipelineBagKeys.SplitNotices] = notices,
        };
        var ran = 0;
        var partsRun = 0;
        try
        {
            for (var part = 0; part < parts.Count; part++)
            {
                if (context.Aborted) break;
                cancellationToken.ThrowIfCancellationRequested();
                context.Bag.Clear();
                foreach (var kv in baseBag) context.Bag[kv.Key] = kv.Value;
                foreach (var kv in parts[part]) context.Bag[kv.Key] = kv.Value;
                _logger.LogDebug("Workflow '{Profile}': part {Part}/{Count}", profile.Id, part + 1, parts.Count);
                ran += await RunStepsAsync(profile, context, tailStart, cancellationToken).ConfigureAwait(false);
                if (!context.Bag.Remove(PipelineBagKeys.SkipSplitPart)) partsRun++;
            }
        }
        finally
        {
            context.Bag.Remove(PipelineBagKeys.SplitNotices);
            context.Bag.Remove(PipelineBagKeys.SkipSplitPart);
            ShowSplitSummary(profile, notices, partsRun);
        }
        return ran;
    }

    private void ShowSplitSummary(PipelineProfile profile, List<IReadOnlyDictionary<string, object>> notices, int partsRun)
    {
        if (notices.Count == 0) return;
        var notifier = _services?.GetService(typeof(IPipelineNotifier)) as IPipelineNotifier;
        if (notifier is null) return;
        try { notifier.ShowSplitSummary(notices, partsRun); }
        catch (Exception ex) { _logger.LogWarning(ex, "Workflow '{Profile}': summary toast failed", profile.Id); }
    }

    // ── Repeat task — TaskId hardcoded here so the executor recognises it without needing a
    //    new IPipelineTask interface variant for control-flow tasks. RepeatTask.cs / EndRepeatTask.cs
    //    in App are no-op markers that surface the tasks in the workflow editor + DI; the actual
    //    loop logic lives below.
    private const string RepeatTaskId = "arestoys.repeat";
    private const string EndRepeatTaskId = "arestoys.end-repeat";

    /// <summary>Run the body slice [repeatIndex+1 .. endIndex-1] as a loop body, repeated
    /// <c>config.count</c> times with <c>config.delayMs</c> between iterations. <c>endIndex</c>
    /// is the position of the matching <see cref="EndRepeatTaskId"/> marker, or
    /// <c>profile.Steps.Count</c> if no End Repeat is present (back-compat: Repeat without End
    /// loops the entire tail). Optional <c>config.cancelCombo</c> registers a temporary global
    /// hotkey via <see cref="ICancelHotkeyRegistry"/> that cancels the inner CTS so the user
    /// can break out of long-running loops.
    /// Returns the body-task invocation count (across all iterations) and the index at which
    /// the outer executor loop should resume — past the End Repeat marker, or end-of-steps.
    /// </summary>
    private async Task<(int Ran, int ResumeIndex)> RunRepeatBlockAsync(PipelineProfile profile, PipelineContext context, int repeatIndex, CancellationToken outerToken)
    {
        var repeatStep = profile.Steps[repeatIndex];
        var rawCount = (int?)repeatStep.Config?["count"] ?? 1;
        var count = Math.Clamp(rawCount, 1, 1000);
        // delayMs is shaped as a string in the catalog (StringParameter, see note in
        // WorkflowActionCatalog.cs) so a JsonNode of type Number can't be cast directly. Read
        // the raw node and accept both shapes — int.TryParse on the string, GetValue on the
        // number — so back-compat profiles authored before the string switch keep working.
        var delayMs = 0;
        var delayNode = repeatStep.Config?["delayMs"];
        if (delayNode is not null)
        {
            try
            {
                delayMs = delayNode.GetValueKind() switch
                {
                    System.Text.Json.JsonValueKind.Number => delayNode.GetValue<int>(),
                    System.Text.Json.JsonValueKind.String when int.TryParse(delayNode.GetValue<string>(), out var ms) => ms,
                    _ => 0,
                };
            }
            catch { delayMs = 0; }
        }
        delayMs = Math.Max(0, delayMs);
        var cancelCombo = (string?)repeatStep.Config?["cancelCombo"];

        // "While held": the body runs once, then again for as long as the workflow's hotkey stays down; Count is
        // ignored. With no hotkey to hold (a menu, the launcher, a manual run) the body runs once.
        Func<bool>? isHeld = null;
        var whileHeld = ReadBool(repeatStep.Config?["whileHeld"]);
        if (whileHeld)
        {
            var keyHold = (IWorkflowKeyHold?)context.Services.GetService(typeof(IWorkflowKeyHold));
            if (keyHold is not null
                && context.Bag.TryGetValue(PipelineBagKeys.WorkflowId, out var idObject) && idObject is string workflowId)
            {
                isHeld = await keyHold.GetProbeAsync(workflowId, outerToken).ConfigureAwait(false);
            }
            count = isHeld is null ? 1 : int.MaxValue;
        }

        // Find the matching End Repeat marker. No nesting support — first End we hit closes
        // this Repeat. If we never find one, the body extends to end-of-workflow (back-compat
        // with the original tail-only behaviour).
        var endIndex = profile.Steps.Count;
        for (var i = repeatIndex + 1; i < profile.Steps.Count; i++)
        {
            if (string.Equals(profile.Steps[i].TaskId, EndRepeatTaskId, StringComparison.Ordinal))
            {
                endIndex = i;
                break;
            }
        }

        _logger.LogInformation("Repeat: {Count} iterations of {BodyCount} body steps (delay {Delay} ms, cancel '{Cancel}', body=[{Start}..{End}])",
            isHeld is null ? count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "while held", endIndex - repeatIndex - 1, delayMs, cancelCombo ?? "(none)", repeatIndex + 1, endIndex - 1);

        using var inner = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        IDisposable? hotkeyToken = null;
        if (!string.IsNullOrWhiteSpace(cancelCombo))
        {
            // Resolve the registry from the context's service provider — Pipeline can't reference
            // Hotkeys directly, so the App-layer DI binding is the bridge. Null result =
            // dev/test contexts without the binding; the loop just runs without a cancel
            // shortcut.
            var registry = (ICancelHotkeyRegistry?)context.Services.GetService(typeof(ICancelHotkeyRegistry));
            if (registry is not null)
            {
                hotkeyToken = registry.Register(cancelCombo, () =>
                {
                    _logger.LogInformation("Repeat: cancel hotkey '{Combo}' pressed — breaking loop", cancelCombo);
                    try { inner.Cancel(); }
                    catch (ObjectDisposedException) { /* loop already exited */ }
                });
            }
        }

        // Snapshot the bag state ONCE before the loop body kicks in. Each iteration after the
        // first restores the bag to this exact state — without this, transient bag keys written
        // by iter N (Capture region's payload_bytes, Save's local_path, etc.) carry over into
        // iter N+1, and tasks with "skip if X already present" shortcuts (CaptureRegionTask:57)
        // wrongly re-use the previous iteration's payload instead of re-prompting the user.
        // Pre-Repeat state survives the snapshot, so anything set outside the loop (a Capture
        // BEFORE the Repeat, an external CaptureCoordinator pre-fill) keeps working correctly.
        var bagSnapshot = new Dictionary<string, object>(context.Bag);

        var ran = 0;
        try
        {
            for (var iter = 0; iter < count; iter++)
            {
                if (inner.Token.IsCancellationRequested || context.Aborted) break;
                // The key is read before every pass after the first, after the delay: a tap runs the body once.
                if (iter > 0 && isHeld is not null && !isHeld()) break;
                _logger.LogDebug("Repeat iteration {Iter}/{Count}", iter + 1, count);

                // Reset bag to pre-Repeat snapshot at the start of every iteration except the
                // first — the first iteration runs against the original bag verbatim.
                if (iter > 0)
                {
                    context.Bag.Clear();
                    foreach (var kv in bagSnapshot) context.Bag[kv.Key] = kv.Value;
                }

                for (var i = repeatIndex + 1; i < endIndex; i++)
                {
                    if (inner.Token.IsCancellationRequested || context.Aborted) break;

                    var bodyStep = profile.Steps[i];
                    if (!bodyStep.Enabled) continue;

                    // Defensive: a nested Repeat inside a Repeat body is unsupported (would
                    // need its own indent + scope tracking). Log and skip — the visual editor
                    // also discourages this via indent depth.
                    if (string.Equals(bodyStep.TaskId, RepeatTaskId, StringComparison.Ordinal))
                    {
                        _logger.LogWarning("Repeat: nested Repeat tasks are not supported — skipping inner Repeat at step {Index}", i + 1);
                        continue;
                    }

                    var bodyTask = _registry!.Resolve(bodyStep.TaskId);
                    if (bodyTask is null)
                    {
                        _logger.LogWarning("Repeat body: task {TaskId} not registered, skipping", bodyStep.TaskId);
                        if (bodyStep.AbortOnError) context.Abort($"task {bodyStep.TaskId} not registered");
                        continue;
                    }

                    ran++;
                    try
                    {
                        await bodyTask.ExecuteAsync(context, bodyStep.Config, inner.Token).ConfigureAwait(false);
                        // Fan-out is not supported inside a Repeat body: the body goes on with the
                        // composite, and the request must not reach a step after the End Repeat.
                        if (context.Bag.Remove(PipelineBagKeys.SplitParts))
                            _logger.LogWarning("Repeat body step {TaskId}: per-part split ignored inside a Repeat block", bodyTask.Id);
                    }
                    catch (OperationCanceledException) when (inner.Token.IsCancellationRequested)
                    {
                        // Cancellation breaks the loop, not an error
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Repeat body step {TaskId} threw on iteration {Iter}", bodyTask.Id, iter + 1);
                        if (bodyStep.AbortOnError) context.Abort($"task {bodyTask.Id} threw: {ex.Message}");
                    }
                }

                if (iter < count - 1 && delayMs > 0 && (isHeld is null || isHeld()))
                {
                    try { await DelayAsync(delayMs, isHeld, inner.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        finally
        {
            hotkeyToken?.Dispose();
        }
        // Resume the outer executor loop AFTER the End Repeat marker (or past end-of-steps when
        // no End was found — in which case endIndex == Steps.Count and the outer loop exits).
        return (ran, endIndex + 1);
    }

    /// <summary>The wait between passes. While held it ends as soon as the key is released, so letting go stops the
    /// loop at once instead of after the rest of the delay.</summary>
    private static async Task DelayAsync(int delayMs, Func<bool>? isHeld, CancellationToken cancellationToken)
    {
        if (isHeld is null)
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            return;
        }

        const int SliceMs = 15;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < delayMs && isHeld())
            await Task.Delay((int)Math.Min(SliceMs, delayMs - watch.ElapsedMilliseconds), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A checkbox value: a JSON bool, or the strings "true"/"false" of profiles written by hand.</summary>
    private static bool ReadBool(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null) return false;
        try
        {
            return node.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.String => bool.TryParse(node.GetValue<string>(), out var b) && b,
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }
}
