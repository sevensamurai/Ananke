using System.Threading.Channels;
using Ananke.Organics.Kernel;
using Ananke.TestHelpers;
using Shouldly;

namespace Ananke.Organics.Tests.Kernel;

[TestFixture]
public class InProcessWorkflowHostTests
{
    private InProcessWorkflowHost _mesh = null!;

    [SetUp]
    public void SetUp()
    {
        _mesh = new InProcessWorkflowHost();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _mesh.DisposeAsync();
    }

    // ── Spawn + ListAlive ───────────────────────────────────────────

    [Test]
    public async Task Spawn_ListAlive_ContainsName()
    {
        await _mesh.StartAsync("cell-1", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell-1").WaitAsync(TimeSpan.FromSeconds(5));

        _mesh.ListActive().ShouldContain("cell-1");
    }

    [Test]
    public async Task Spawn_DuplicateName_Throws()
    {
        await _mesh.StartAsync("cell-1", WorkflowLoops.Park);

        await Should.ThrowAsync<InvalidOperationException>(
            () => _mesh.StartAsync("cell-1", WorkflowLoops.Park));
    }

    // ── KillAsync ───────────────────────────────────────────────────

    [Test]
    public async Task KillAsync_RemovesFromAlive()
    {
        await _mesh.StartAsync("cell-1", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell-1").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.StopAsync("cell-1");

        _mesh.ListActive().ShouldNotContain("cell-1");
    }

    [Test]
    public async Task KillAsync_CancelsToken()
    {
        var wasCancelled = false;
        await _mesh.StartAsync("cell-1", async ct =>
        {
            try { await WorkflowLoops.Park(ct); }
            catch (OperationCanceledException) { wasCancelled = true; }
        });
        await _mesh.WhenStartedAsync("cell-1").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.StopAsync("cell-1");

        wasCancelled.ShouldBeTrue();
    }

    [Test]
    public async Task KillAsync_UnknownName_NoOp()
    {
        await Should.NotThrowAsync(() => _mesh.StopAsync("nonexistent"));
    }

    // ── DisposeAsync ────────────────────────────────────────────────

    [Test]
    public async Task DisposeAsync_KillsAll()
    {
        var cancelCount = 0;
        for (var i = 0; i < 3; i++)
        {
            await _mesh.StartAsync($"cell-{i}", async ct =>
            {
                try { await WorkflowLoops.Park(ct); }
                catch (OperationCanceledException) { Interlocked.Increment(ref cancelCount); }
            });
            await _mesh.WhenStartedAsync($"cell-{i}").WaitAsync(TimeSpan.FromSeconds(5));
        }

        await _mesh.DisposeAsync();

        _mesh.ListActive().ShouldBeEmpty();
        cancelCount.ShouldBe(3);
    }

    [Test]
    public async Task DisposeAsync_CellStartedWhileDisposing_IsRefused()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mesh.StartAsync("slow", _ => release.Task); // ignores its token, so the dispose waits on it
        await _mesh.WhenStartedAsync("slow").WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = _mesh.DisposeAsync().AsTask();
        try
        {
            dispose.IsCompleted.ShouldBeFalse();

            await Should.ThrowAsync<ObjectDisposedException>(() => _mesh.StartAsync("late", WorkflowLoops.Park));

            _mesh.ListActive().ShouldNotContain("late");
        }
        finally
        {
            release.SetResult(); // or the dispose, and the teardown's after it, never ends
        }
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task CrashedLoop_RemovedFromAlive()
    {
        await _mesh.StartAsync("crasher", _ => throw new ApplicationException("boom"));
        await _mesh.WhenStoppedAsync("crasher").WaitAsync(TimeSpan.FromSeconds(5));

        _mesh.ListActive().ShouldNotContain("crasher");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LoopEndsOnItsOwn_ItsTokenSourceIsDisposed(bool throws)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopToken = CancellationToken.None;
        await _mesh.StartAsync("cell", async ct =>
        {
            loopToken = ct;
            _ = ct.WaitHandle;
            await release.Task;
            if (throws)
                throw new ApplicationException("boom");
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = _mesh.WhenStoppedAsync("cell");

        release.SetResult();

        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Should.Throw<ObjectDisposedException>(() => loopToken.WaitHandle);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task StopOrPauseRacingALoopThatEndsOnItsOwn_CompletesWithoutObjectDisposedException(bool pause, bool throws)
    {
        for (var i = 0; i < 1000; i++)
        {
            var name = $"cell-{i}";
            var release = new TaskCompletionSource(); // the loop ends inline, on the thread that releases it
            await _mesh.StartAsync(name, async _ =>
            {
                await release.Task; // ignores its token, so it ends on its own
                if (throws)
                    throw new ApplicationException("boom");
            });
            await _mesh.WhenStartedAsync(name).WaitAsync(TimeSpan.FromSeconds(5));
            var stopped = _mesh.WhenStoppedAsync(name);

            using var go = new Barrier(2);
            var ending = Task.Run(() =>
            {
                go.SignalAndWait();
                release.SetResult();
            });
            var racing = Task.Run(() =>
            {
                go.SignalAndWait();
                return pause ? _mesh.PauseAsync(name) : _mesh.StopAsync(name);
            });

            await Should.NotThrowAsync(() => Task.WhenAll(ending, racing).WaitAsync(TimeSpan.FromSeconds(5)));
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
            if (!pause) // a loop that returns once paused stays a paused cell
                _mesh.ListActive().ShouldNotContain(name);
        }
    }

    // ── Pause / Resume ──────────────────────────────────────────────

    [Test]
    public async Task PauseAsync_CellStaysAlive()
    {
        await _mesh.StartAsync("cell", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.PauseAsync("cell");

        _mesh.ListActive().ShouldContain("cell");
    }

    [Test]
    public async Task PauseAsync_BlocksNextIteration()
    {
        var gate = Channel.CreateUnbounded<int>();
        var iteration = 0;
        await _mesh.StartAsync("cell", async ct =>
        {
            while (!ct.IsCancellationRequested)
                await gate.Writer.WriteAsync(Interlocked.Increment(ref iteration), ct);
        });

        // Observe at least two iterations to confirm the loop is running
        await gate.Reader.ReadAsync();
        await gate.Reader.ReadAsync();

        await _mesh.PauseAsync("cell");
        await _mesh.WhenPausedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        // Drain any items written between our last read and the loop stopping —
        // WhenPausedAsync guarantees the loop is fully done, so after the drain
        // the channel must stay empty forever.
        while (gate.Reader.TryRead(out _)) { }
        gate.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Test]
    public async Task ResumeAsync_CellContinues()
    {
        var gate = Channel.CreateUnbounded<int>();
        var iteration = 0;
        await _mesh.StartAsync("cell", async ct =>
        {
            while (!ct.IsCancellationRequested)
                await gate.Writer.WriteAsync(Interlocked.Increment(ref iteration), ct);
        });

        // Confirm running, then pause
        await gate.Reader.ReadAsync();
        await _mesh.PauseAsync("cell");
        await _mesh.WhenPausedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        var countAtPause = Volatile.Read(ref iteration);

        // Drain leftover pre-pause items — otherwise the post-resume read below can be
        // satisfied by a stale item instead of a genuinely new post-resume iteration.
        while (gate.Reader.TryRead(out _)) { }

        // Resume and wait for at least one new iteration
        await _mesh.ResumeAsync("cell");
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        await gate.Reader.ReadAsync();

        Volatile.Read(ref iteration).ShouldBeGreaterThan(countAtPause);
    }

    [Test]
    public async Task ResumeAsync_LoopCrashes_RemovedFromListActive()
    {
        var runs = 0;
        await _mesh.StartAsync("cell", ct =>
            Interlocked.Increment(ref runs) == 1
                ? WorkflowLoops.Park(ct)
                : throw new ApplicationException("boom"));
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        await _mesh.PauseAsync("cell");
        await _mesh.WhenPausedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.ResumeAsync("cell");
        await _mesh.WhenStoppedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        _mesh.ListActive().ShouldNotContain("cell");
    }

    [Test]
    public async Task ResumeAsync_PauseStillUnwinding_WaitsForTheOldLoop()
    {
        var firstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        await _mesh.StartAsync("cell", async ct =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                firstRun.SetResult();
                await release.Task; // ignores its token, so the pause cannot unwind it yet
            }
            else
            {
                secondRun.TrySetResult();
                await WorkflowLoops.Park(ct);
            }
        });
        await firstRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pause = _mesh.PauseAsync("cell");

        var resume = _mesh.ResumeAsync("cell");

        resume.IsCompleted.ShouldBeFalse();
        Volatile.Read(ref runs).ShouldBe(1);
        release.SetResult();
        await pause.WaitAsync(TimeSpan.FromSeconds(5));
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        await secondRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Read(ref runs).ShouldBe(2);
    }

    [Test]
    public async Task StartAsync_StoppedLoopStillRunning_OldLoopLeavesTheNewCell()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mesh.StartAsync("cell", _ => release.Task); // ignores its token
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        var oldStopped = _mesh.WhenStoppedAsync("cell");
        try { await _mesh.StopAsync("cell", new CancellationToken(canceled: true)); }
        catch (OperationCanceledException) { /* the stop gave up waiting; the old loop still runs */ }

        await _mesh.StartAsync("cell", WorkflowLoops.Park);
        release.SetResult();
        await oldStopped.WaitAsync(TimeSpan.FromSeconds(5));

        _mesh.ListActive().ShouldContain("cell");
    }

    [Test]
    public async Task PauseAsync_ThenStopAsync_GracefulShutdown()
    {
        await _mesh.StartAsync("cell", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.PauseAsync("cell");
        await _mesh.StopAsync("cell");

        _mesh.ListActive().ShouldNotContain("cell");
    }

    [Test]
    public async Task PauseAsync_CallerTokenFires_CellSettlesPausedAndItsTokenSourceIsDisposed()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopToken = CancellationToken.None;
        var runs = 0;
        await _mesh.StartAsync("cell", ct =>
        {
            if (Interlocked.Increment(ref runs) > 1)
                return WorkflowLoops.Park(ct);
            loopToken = ct;
            return release.Task; // ignores its token, so the pause cannot unwind it yet
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        var pause = _mesh.PauseAsync("cell", caller.Token);

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => pause.WaitAsync(TimeSpan.FromSeconds(5)));
        _mesh.ListActive().ShouldContain("cell");
        var paused = _mesh.WhenPausedAsync("cell");
        release.SetResult();
        await paused.WaitAsync(TimeSpan.FromSeconds(5));
        Should.Throw<ObjectDisposedException>(() => loopToken.WaitHandle);
        await _mesh.ResumeAsync("cell");
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        _mesh.ListActive().ShouldContain("cell");
    }

    [Test]
    public async Task PauseAsync_LoopCrashesOnceMarkedPaused_RemovedFromListActive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mesh.StartAsync("cell", async _ =>
        {
            await release.Task; // ignores its token
            throw new ApplicationException("boom");
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        var pause = _mesh.PauseAsync("cell");

        release.SetResult();

        await pause.WaitAsync(TimeSpan.FromSeconds(5));
        _mesh.ListActive().ShouldNotContain("cell");
    }

    [Test]
    public async Task StopAsync_PausedCell_DoesNotCancelItsDisposedTokenSource()
    {
        await _mesh.StartAsync("cell", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        await _mesh.PauseAsync("cell");

        await Should.NotThrowAsync(() => _mesh.StopAsync("cell"));

        _mesh.ListActive().ShouldNotContain("cell");
    }

    [Test]
    public async Task ResumeAsync_PauseStillUnwinding_PauseSettlesBeforeTheNewLoopStarts()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAtResume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = Task.CompletedTask;
        var runs = 0;
        await _mesh.StartAsync("cell", ct =>
        {
            if (Interlocked.Increment(ref runs) == 1)
                return release.Task; // ignores its token, so the pause cannot unwind it yet
            pausedAtResume.TrySetResult(paused.IsCompleted);
            return WorkflowLoops.Park(ct);
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        var pause = _mesh.PauseAsync("cell");
        paused = _mesh.WhenPausedAsync("cell");
        var resume = _mesh.ResumeAsync("cell");

        release.SetResult();

        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        (await pausedAtResume.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        await pause.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task StopAsync_CallerTokenFires_LoopKeepsItsTokenSourceUntilItEnds()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopEnded = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopToken = CancellationToken.None;
        await _mesh.StartAsync("cell", async ct =>
        {
            loopToken = ct;
            await release.Task; // ignores its token, so the stop cannot unwind it yet
            try
            {
                _ = ct.WaitHandle;
                loopEnded.SetResult(null);
            }
            catch (Exception e) { loopEnded.SetResult(e); }
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        var stop = _mesh.StopAsync("cell", caller.Token);

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
        release.SetResult();
        (await loopEnded.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeNull();
        await TokenSourceDisposed(loopToken).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task DisposeAsync_CellsSlowToUnwind_EveryCellIsCancelledBeforeAnyIsWaitedOn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new List<TaskCompletionSource>();
        for (var i = 0; i < 3; i++)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancelled.Add(seen);
            await _mesh.StartAsync($"cell-{i}", async ct =>
            {
                try { await WorkflowLoops.Park(ct); }
                catch (OperationCanceledException) { seen.SetResult(); }
                await release.Task; // slow to unwind once cancelled
            });
            await _mesh.WhenStartedAsync($"cell-{i}").WaitAsync(TimeSpan.FromSeconds(5));
        }

        var dispose = _mesh.DisposeAsync().AsTask();
        try
        {
            await Task.WhenAll(cancelled.Select(c => c.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            dispose.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.SetResult(); // or the dispose, and the teardown's after it, never ends
        }
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task PauseAsync_CallbackOnTheLoopsTokenThrows_DoesNotThrowAndThePauseTakesEffect()
    {
        // WhenStartedAsync completes just before the loop is invoked, so each run signals once
        // its callback is registered: a pause before that would run the callback inside Register.
        var runs = 0;
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mesh.StartAsync("cell", ct =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                ct.Register(() => throw new ApplicationException("callback"));
                registered.SetResult();
            }
            else
            {
                resumed.TrySetResult();
            }
            return WorkflowLoops.Park(ct);
        });
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Should.NotThrowAsync(() => _mesh.PauseAsync("cell").WaitAsync(TimeSpan.FromSeconds(5)));

        await _mesh.WhenPausedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        _mesh.ListActive().ShouldContain("cell");
        await _mesh.ResumeAsync("cell");
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Read(ref runs).ShouldBe(2);
    }

    [TestCase("disposed")]
    [TestCase("wrapped")]
    [TestCase("aggregated")]
    public async Task PauseAsync_CancellationSurfacesAsAnotherException_CellIsPausedNotCrashed(string surfacesAs)
    {
        await _mesh.StartAsync("cell", async ct =>
        {
            try { await WorkflowLoops.Park(ct); }
            catch (OperationCanceledException e)
            {
                throw surfacesAs switch
                {
                    "disposed" => new ObjectDisposedException("connection"),
                    "wrapped" => new InvalidOperationException("read failed", e),
                    _ => new AggregateException(new InvalidOperationException("flush failed"), e),
                };
            }
        });
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        await _mesh.PauseAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        _mesh.ListActive().ShouldContain("cell");
        await _mesh.ResumeAsync("cell");
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));
        _mesh.ListActive().ShouldContain("cell");
    }

    // The source is disposed by a continuation of the loop's end, so this polls until it is.
    private static async Task TokenSourceDisposed(CancellationToken token)
    {
        while (true)
        {
            try { _ = token.WaitHandle; }
            catch (ObjectDisposedException) { return; }
            await Task.Delay(10);
        }
    }

    [Test]
    public async Task ResumeAsync_NotPaused_NoOp()
    {
        await _mesh.StartAsync("cell", WorkflowLoops.Park);
        await _mesh.WhenStartedAsync("cell").WaitAsync(TimeSpan.FromSeconds(5));

        // Should not throw
        await Should.NotThrowAsync(() => _mesh.ResumeAsync("cell"));
    }

    [Test]
    public async Task PauseAsync_UnknownCell_NoOp()
    {
        await Should.NotThrowAsync(() => _mesh.PauseAsync("nonexistent"));
    }

    [Test]
    public async Task ResumeAsync_UnknownCell_NoOp()
    {
        await Should.NotThrowAsync(() => _mesh.ResumeAsync("nonexistent"));
    }
}
