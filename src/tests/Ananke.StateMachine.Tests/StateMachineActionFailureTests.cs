using Ananke.TestHelpers;
using Shouldly;

namespace Ananke.StateMachine.Tests;

/// <summary>
/// A transition's action that throws must not leave <see cref="StateMachine{S,T}.CurrentWork"/>
/// on a task that never completes, and the next transition must run normally.
/// </summary>
[TestFixture]
public class StateMachineActionFailureTests
{
    public enum FailingAction { BuilderOnExit, MachineOnExit, OnInterrupt, WithAction, BuilderOnEnter }

    [TestCase(FailingAction.BuilderOnExit)]
    [TestCase(FailingAction.MachineOnExit)]
    [TestCase(FailingAction.OnInterrupt)]
    [TestCase(FailingAction.WithAction)]
    [TestCase(FailingAction.BuilderOnEnter)]
    public async Task FireAsync_ActionThrows_CurrentWorkCompletesAndNextTransitionRuns(FailingAction failing)
    {
        var fail = true;
        Task? seenDuringAction = null;
        StateMachine<SimplePhase, SimpleAction>? machine = null;

        Task Act(FailingAction at)
        {
            if (!fail || at != failing)
                return Task.CompletedTask;
            seenDuringAction = machine!.CurrentWork;
            throw new InvalidOperationException($"{at} failed");
        }

        using var created = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork)
                        .WithAction((_, _) => Act(FailingAction.WithAction))
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork)
                    .From(SimplePhase.Paperwork).On(SimpleAction.Complete).To(SimplePhase.Done)
                    .State(SimplePhase.Searching).OnExit((_, _) => Act(FailingAction.BuilderOnExit))
                    .State(SimplePhase.Paperwork).OnEnter((_, _) => Act(FailingAction.BuilderOnEnter)))
            .OnExit(SimplePhase.Searching, () => Act(FailingAction.MachineOnExit))
            .OnInterrupt((_, _) => Act(FailingAction.OnInterrupt))
            .OnEnter(SimplePhase.Paperwork, WorkflowLoops.Park)
            .OnEnter(SimplePhase.Done, WorkflowLoops.Park);
        machine = created;

        var firing = failing == FailingAction.OnInterrupt ? SimpleAction.Interrupt : SimpleAction.StartPaperwork;
        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(firing).WaitAsync(TimeSpan.FromSeconds(5)));
        thrown.Message.ShouldBe($"{failing} failed");

        ((object?)seenDuringAction).ShouldNotBeNull();
        await Should.ThrowAsync<TaskCanceledException>(
            async () => await seenDuringAction.WaitAsync(TimeSpan.FromSeconds(5)));

        fail = false;
        var next = machine.CurrentState == SimplePhase.Searching ? SimpleAction.StartPaperwork : SimpleAction.Complete;
        var result = await machine.FireAsync(next).WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.ShouldBeTrue();
        var work = machine.CurrentWork;
        ((object?)work).ShouldNotBeNull();
        work.IsCompleted.ShouldBeFalse("the next state's work runs until the machine leaves it");
    }

    [TestCase(FailingAction.BuilderOnExit)]
    [TestCase(FailingAction.MachineOnExit)]
    [TestCase(FailingAction.OnInterrupt)]
    public async Task FireAsync_ExitThrows_OldStateWorkRunsAgain(FailingAction failing)
    {
        var fail = false;
        var searchingStarts = 0;

        Task Act(FailingAction at) =>
            fail && at == failing ? throw new InvalidOperationException($"{at} failed") : Task.CompletedTask;

        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Done, b => b
                    .From(SimplePhase.Done).On(SimpleAction.Complete).To(SimplePhase.Searching)
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork)
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork)
                    .State(SimplePhase.Searching).OnExit((_, _) => Act(FailingAction.BuilderOnExit)))
            .OnExit(SimplePhase.Searching, () => Act(FailingAction.MachineOnExit))
            .OnInterrupt((_, _) => Act(FailingAction.OnInterrupt))
            .OnEnter(SimplePhase.Searching, ct =>
            {
                Interlocked.Increment(ref searchingStarts);
                return WorkflowLoops.Park(ct);
            });
        (await machine.FireAsync(SimpleAction.Complete).WaitAsync(TimeSpan.FromSeconds(5))).Success.ShouldBeTrue();
        await machine.WhenEnteredAsync(SimplePhase.Searching).WaitAsync(TimeSpan.FromSeconds(5));
        var firstWork = machine.CurrentWork;

        fail = true;
        var firing = failing == FailingAction.OnInterrupt ? SimpleAction.Interrupt : SimpleAction.StartPaperwork;
        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(firing).WaitAsync(TimeSpan.FromSeconds(5)));

        machine.CurrentState.ShouldBe(SimplePhase.Searching);
        await machine.WhenEnteredAsync(SimplePhase.Searching).WaitAsync(TimeSpan.FromSeconds(5));
        searchingStarts.ShouldBe(2, "the machine is still in the old state, so its work starts again");
        var work = machine.CurrentWork;
        ((object?)work).ShouldNotBeNull();
        work.ShouldNotBeSameAs(firstWork);
        work.IsCompleted.ShouldBeFalse("the old state's work runs until the machine leaves it");
    }

    [TestCase(FailingAction.MachineOnExit)]
    [TestCase(FailingAction.OnInterrupt)]
    public async Task FireAsync_ExitThrowsAfterDispose_NoStateWorkStarts(FailingAction failing)
    {
        var searchingStarts = 0;
        var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = false;

        async Task Act(FailingAction at)
        {
            if (!blocking || at != failing)
                return;
            hookEntered.TrySetResult();
            await hookRelease.Task;
        }

        var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Done, b => b
                    .From(SimplePhase.Done).On(SimpleAction.Complete).To(SimplePhase.Searching)
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork)
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork))
            .OnExit(SimplePhase.Searching, () => Act(FailingAction.MachineOnExit))
            .OnInterrupt((_, _) => Act(FailingAction.OnInterrupt))
            .OnEnter(SimplePhase.Searching, ct =>
            {
                Interlocked.Increment(ref searchingStarts);
                return WorkflowLoops.Park(ct);
            });
        (await machine.FireAsync(SimpleAction.Complete).WaitAsync(TimeSpan.FromSeconds(5))).Success.ShouldBeTrue();
        await machine.WhenEnteredAsync(SimplePhase.Searching).WaitAsync(TimeSpan.FromSeconds(5));

        blocking = true;
        var firing = failing == FailingAction.OnInterrupt ? SimpleAction.Interrupt : SimpleAction.StartPaperwork;
        var fire = machine.FireAsync(firing);
        await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        machine.Dispose();
        hookRelease.SetException(new InvalidOperationException($"{failing} failed"));

        var thrown = await Should.ThrowAsync<InvalidOperationException>(async () => await fire.WaitAsync(TimeSpan.FromSeconds(5)));
        thrown.ShouldNotBeOfType<ObjectDisposedException>("the hook's exception reaches the caller");
        thrown.Message.ShouldBe($"{failing} failed");
        machine.CurrentWork.ShouldBeNull("a disposed machine starts no state work");
        searchingStarts.ShouldBe(1, "the old state's work does not start again after Dispose");
    }

    [Test]
    public async Task FireAsync_ExitThrowsInStateWhoseWorkNeverStarted_WorkStaysUnstarted()
    {
        var searchingStarts = 0;
        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork))
            .OnExit(SimplePhase.Searching, () => throw new InvalidOperationException("OnExit failed"))
            .OnEnter(SimplePhase.Searching, ct =>
            {
                Interlocked.Increment(ref searchingStarts);
                return WorkflowLoops.Park(ct);
            });

        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(SimpleAction.StartPaperwork).WaitAsync(TimeSpan.FromSeconds(5)));

        machine.CurrentState.ShouldBe(SimplePhase.Searching);
        machine.CurrentWork.ShouldBeNull("the initial state's work never ran, so there is nothing to start again");
        searchingStarts.ShouldBe(0);
    }

    [Test]
    public async Task FireAsync_ExitThrowsAfterStateWorkFinished_WorkDoesNotRunAgain()
    {
        var fail = false;
        var searchingStarts = 0;
        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Done, b => b
                    .From(SimplePhase.Done).On(SimpleAction.Complete).To(SimplePhase.Searching)
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork))
            .OnExit(SimplePhase.Searching, () =>
                fail ? throw new InvalidOperationException("OnExit failed") : Task.CompletedTask)
            .OnEnter(SimplePhase.Searching, _ =>
            {
                Interlocked.Increment(ref searchingStarts);
                return Task.CompletedTask;
            });
        (await machine.FireAsync(SimpleAction.Complete).WaitAsync(TimeSpan.FromSeconds(5))).Success.ShouldBeTrue();
        await machine.WhenEnteredAsync(SimplePhase.Searching).WaitAsync(TimeSpan.FromSeconds(5));
        await machine.CurrentWork!.WaitAsync(TimeSpan.FromSeconds(5));

        fail = true;
        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(SimpleAction.StartPaperwork).WaitAsync(TimeSpan.FromSeconds(5)));

        machine.CurrentState.ShouldBe(SimplePhase.Searching);
        searchingStarts.ShouldBe(1, "the state's work had already finished, so a failed exit does not run it again");
    }

    [TestCase(FailingAction.WithAction)]
    [TestCase(FailingAction.BuilderOnEnter)]
    public async Task FireAsync_ActionOrEnterThrowsAfterStateChanged_NewStateWorkRuns(FailingAction failing)
    {
        Task Act(FailingAction at) =>
            at == failing ? throw new InvalidOperationException($"{at} failed") : Task.CompletedTask;

        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.StartPaperwork).To(SimplePhase.Paperwork)
                        .WithAction((_, _) => Act(FailingAction.WithAction))
                    .State(SimplePhase.Paperwork).OnEnter((_, _) => Act(FailingAction.BuilderOnEnter)))
            .OnEnter(SimplePhase.Paperwork, WorkflowLoops.Park);

        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(SimpleAction.StartPaperwork).WaitAsync(TimeSpan.FromSeconds(5)));

        machine.CurrentState.ShouldBe(SimplePhase.Paperwork);
        await machine.WhenEnteredAsync(SimplePhase.Paperwork).WaitAsync(TimeSpan.FromSeconds(5));
        var work = machine.CurrentWork;
        ((object?)work).ShouldNotBeNull();
        work.IsCompleted.ShouldBeFalse("the new state's work runs until the machine leaves it");
    }

    [Test]
    public async Task FireAsync_InterruptExitActionThrows_InterruptStackUnchanged()
    {
        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork))
            .OnInterrupt((_, _) => throw new InvalidOperationException("OnInterrupt failed"));

        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(SimpleAction.Interrupt).WaitAsync(TimeSpan.FromSeconds(5)));

        machine.CurrentState.ShouldBe(SimplePhase.Searching);
        machine.IsInterrupted.ShouldBeFalse("the interrupt did not happen, so nothing waits to be resumed");
    }

    [Test]
    public async Task FireAsync_ResumeExitActionThrows_InterruptStackKeepsTheStateToResume()
    {
        var fail = false;
        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork)
                    .From(SimplePhase.Paperwork).On(SimpleAction.Resume).ToResume()
                    .State(SimplePhase.Paperwork).OnExit((_, _) =>
                        fail ? throw new InvalidOperationException("OnExit failed") : Task.CompletedTask));
        (await machine.FireAsync(SimpleAction.Interrupt)).Success.ShouldBeTrue();

        fail = true;
        await Should.ThrowAsync<InvalidOperationException>(
            async () => await machine.FireAsync(SimpleAction.Resume).WaitAsync(TimeSpan.FromSeconds(5)));
        machine.CurrentState.ShouldBe(SimplePhase.Paperwork);
        machine.IsInterrupted.ShouldBeTrue("the resume did not happen, so the interrupted state still waits");

        fail = false;
        var result = await machine.FireAsync(SimpleAction.Resume).WaitAsync(TimeSpan.FromSeconds(5));
        result.Success.ShouldBeTrue();
        result.CurrentState.ShouldBe(SimplePhase.Searching);
    }

    [Test]
    public async Task FireAsync_InterruptTransition_OnInterruptReceivesTheTransitionToken()
    {
        CancellationToken received = default;
        using var machine = StateMachine.Create<SimplePhase, SimpleAction>(
                SimplePhase.Searching, b => b
                    .From(SimplePhase.Searching).On(SimpleAction.Interrupt).ToInterrupt(SimplePhase.Paperwork))
            .OnInterrupt((_, ct) =>
            {
                received = ct;
                return Task.CompletedTask;
            });
        using var cts = new CancellationTokenSource();

        var result = await machine.FireAsync(SimpleAction.Interrupt, ct: cts.Token);

        result.Success.ShouldBeTrue();
        received.ShouldBe(cts.Token);
    }
}
