using TransitLab.Services;

// Issue #94: a stand-in plate solver for the fallback-solver tests.
sealed class FakeFrameSolver(string name, Func<string, bool> solves, List<string> calls) : PlateSolveService.IFrameSolver
{
    public Func<string, bool> CanStart = _ => true;
    public int BeginCalls;
    public string Name => name;
    public bool IsOnline => false;
    public Task BeginRunAsync(int maxFrames, CancellationToken ct) { BeginCalls++; return Task.CompletedTask; }
    public Task<PlateSolveService.Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null)
    {
        calls.Add($"{name}:{path}");
        if (!CanStart(path)) return Task.FromResult(new PlateSolveService.Result(false, "it can't be started", SolverUnavailable: true));
        return Task.FromResult(new PlateSolveService.Result(solves(path), solves(path) ? "ok" : "no solution"));
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
