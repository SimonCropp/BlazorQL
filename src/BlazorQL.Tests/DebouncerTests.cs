/// <summary>
/// The trailing-edge debounce behind every editor-change handler. Nothing awaits the task it
/// starts, so what it does with a failure is the whole of what anyone will ever learn about one.
/// </summary>
public class DebouncerTests
{
    [Test]
    public async Task OnlyTheLastActionInTheWindowRuns()
    {
        List<int> ran = [];
        using var debouncer = new Debouncer(20);

        debouncer.Run(() =>
        {
            ran.Add(1);
            return Task.CompletedTask;
        });
        debouncer.Run(() =>
        {
            ran.Add(2);
            return Task.CompletedTask;
        });

        await WaitFor(() => ran.Count > 0);

        await Assert.That(ran).IsEquivalentTo(lastOnly, CollectionOrdering.Matching);
    }

    static readonly int[] lastOnly = [2];

    [Test]
    public async Task DisposeCancelsAPendingAction()
    {
        var ran = false;
        // A window wide enough that a busy CI runner cannot let it lapse between Run and Dispose.
        var debouncer = new Debouncer(200);
        debouncer.Run(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        debouncer.Dispose();

        await Task.Delay(600);

        await Assert.That(ran).IsFalse();
    }

    /// <summary>
    /// A caller still running when its owner went away, such as a schema load that lands after the
    /// IDE was disposed, used to restart the timer, and the action then ran against a disposed
    /// component.
    /// </summary>
    [Test]
    public async Task RunAfterDisposeDoesNothing()
    {
        var ran = false;
        var debouncer = new Debouncer(20);
        debouncer.Dispose();

        debouncer.Run(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        await Task.Delay(200);

        await Assert.That(ran).IsFalse();
    }

    /// <summary>Cancel drops what is waiting without ending the debouncer, unlike Dispose.</summary>
    [Test]
    public async Task RunAfterCancelStillRuns()
    {
        var ran = false;
        using var debouncer = new Debouncer(20);
        debouncer.Cancel();

        debouncer.Run(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await WaitFor(() => ran);
        await Assert.That(ran).IsTrue();
    }

    [Test]
    public async Task CancelDropsAPendingAction()
    {
        var ran = false;
        // A window wide enough that a busy CI runner cannot let it lapse between Run and Cancel.
        using var debouncer = new Debouncer(200);

        debouncer.Run(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        debouncer.Cancel();
        await Task.Delay(600);

        await Assert.That(ran).IsFalse();
    }

    /// <summary>Cancel closes a window rather than the debouncer, unlike Dispose.</summary>
    [Test]
    public async Task ARunAfterCancelStillHappens()
    {
        var ran = false;
        using var debouncer = new Debouncer(20);

        debouncer.Run(() => Task.CompletedTask);
        debouncer.Cancel();
        debouncer.Run(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await WaitFor(() => ran);

        await Assert.That(ran).IsTrue();
    }

    // Console.Error is process-wide, so nothing else may run while it is swapped out.
    [Test]
    [NotInParallel]
    public async Task AFailingActionIsReportedRatherThanLost()
    {
        var written = new StringWriter();
        var original = Console.Error;
#pragma warning disable TUnit0055
        Console.SetError(written);
#pragma warning restore TUnit0055
        try
        {
            using var debouncer = new Debouncer(20);
            debouncer.Run(() => throw new InvalidOperationException("the editor is gone"));

            await WaitFor(() => written.ToString().Length > 0);
        }
        finally
        {
#pragma warning disable TUnit0055
            Console.SetError(original);
#pragma warning restore TUnit0055
        }

        await Assert.That(written.ToString()).Contains("the editor is gone");
    }

    static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }
}