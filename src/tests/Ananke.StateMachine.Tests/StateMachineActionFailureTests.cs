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
        machine.CurrentWork.ShouldBeNull("no state work was started by the failed transition");

        fail = false;
        var next = machine.CurrentState == SimplePhase.Searching ? SimpleAction.StartPaperwork : SimpleAction.Complete;
        var result = await machine.FireAsync(next).WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.ShouldBeTrue();
        var work = machine.CurrentWork;
        ((object?)work).ShouldNotBeNull();
        work.IsCompleted.ShouldBeFalse("the next state's work runs until the machine leaves it");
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
