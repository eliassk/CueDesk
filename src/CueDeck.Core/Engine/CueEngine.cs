using System.Collections.Concurrent;
using System.Diagnostics;
using CueDeck.Core.Audio;
using CueDeck.Core.Control;
using CueDeck.Core.Model;

namespace CueDeck.Core.Engine;

/// <summary>Posts work to the UI thread. The app MUST set this at startup.</summary>
public static class Ui
{
    public static Action<Action> Post { get; set; } = a => a();
}

/// <summary>Fires cues and runs their pre-wait, action, post-wait and continue chain.</summary>
public sealed class CueEngine(AudioRouter? audio, Connections connections)
{
    private readonly ConcurrentDictionary<Guid, Running> _running = new();
    private CancellationTokenSource _all = new();

    public Show Show { get; set; } = new();

    public event Action<Cue, Exception>? CueFailed;

    public bool IsAnythingRunning => !_running.IsEmpty;

    /// <summary>Fires the cue and whatever its continue mode chains after it.</summary>
    public void Go(Cue cue) => _ = FireAsync(cue, _all.Token);

    /// <summary>The cue the playhead moves to after GO on <paramref name="cue"/>: past the whole continue chain.</summary>
    public Cue? NextAfterGo(Cue cue, IReadOnlyList<Cue> flatRows)
    {
        cue = EntryCue(cue);
        var list = Show.ContainerOf(cue);
        if (list is null) return null;
        var j = list.IndexOf(cue);
        while (list[j].Continue != ContinueMode.DoNotContinue && j + 1 < list.Count) j++;
        var last = LastDescendant(list[j]);
        var idx = IndexOf(flatRows, last);
        return idx >= 0 && idx + 1 < flatRows.Count ? flatRows[idx + 1] : null;
    }

    /// <summary>The cue GO actually fires: the first child of a step-through group, else the cue itself.</summary>
    public static Cue EntryCue(Cue cue) =>
        cue is GroupCue { Mode: GroupMode.StepThrough, Children.Count: > 0 } g ? EntryCue(g.Children[0]) : cue;

    private static int IndexOf(IReadOnlyList<Cue> rows, Cue c)
    {
        for (var i = 0; i < rows.Count; i++) if (rows[i] == c) return i;
        return -1;
    }

    private static Cue LastDescendant(Cue c) => c is GroupCue { Children.Count: > 0 } g ? LastDescendant(g.Children[^1]) : c;

    /// <summary>Stops everything at once and cancels pending waits.</summary>
    public void StopAll(double fade = 0)
    {
        var old = Interlocked.Exchange(ref _all, new CancellationTokenSource());
        foreach (var r in _running.Values) r.Stop(fade);
        old.Cancel();
    }

    /// <summary>Fades all audio out over the show's panic time, then stops everything.</summary>
    public void Panic() => StopAll(Math.Max(0.05, Show.PanicFadeSeconds));

    private Cue? NextSibling(Cue cue)
    {
        var list = Show.ContainerOf(cue);
        if (list is null) return null;
        var i = list.IndexOf(cue);
        return i >= 0 && i + 1 < list.Count ? list[i + 1] : null;
    }

    private async Task FireAsync(Cue cue, CancellationToken showToken, bool chain = true)
    {
        var run = new Running(cue, CancellationTokenSource.CreateLinkedTokenSource(showToken));
        // A cue fired again while still running replaces its previous instance.
        if (_running.TryGetValue(cue.Id, out var previous)) previous.Stop(0.05);
        _running[cue.Id] = run;
        var ct = run.Cts.Token;
        Task? continued = null;

        try
        {
            if (cue.PreWait > 0)
            {
                SetState(cue, CueState.PreWait);
                await Task.Delay(TimeSpan.FromSeconds(cue.PreWait), ct);
            }

            if (chain && cue.Continue == ContinueMode.AutoContinue && NextSibling(cue) is { } next)
                continued = ContinueAfter(next, cue.PostWait, showToken);

            SetState(cue, CueState.Running);
            run.Clock.Start();
            await ExecuteAsync(cue, run, ct);
            SetState(cue, CueState.Done);

            if (chain && cue.Continue == ContinueMode.AutoFollow && NextSibling(cue) is { } follow && !showToken.IsCancellationRequested)
                _ = FireAsync(follow, showToken);
        }
        catch (OperationCanceledException)
        {
            SetState(cue, CueState.Idle);
        }
        catch (Exception ex)
        {
            Ui.Post(() => { cue.State = CueState.Error; cue.Error = ex.Message; });
            CueFailed?.Invoke(cue, ex);
            // A failed cue MUST NOT break the chain; the operator may rely on the cues after it.
            if (chain && cue.Continue == ContinueMode.AutoFollow && NextSibling(cue) is { } follow && !showToken.IsCancellationRequested)
                _ = FireAsync(follow, showToken);
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<Guid, Running>(cue.Id, run));
        }

        if (continued is not null) await continued;
    }

    private async Task ContinueAfter(Cue next, double postWait, CancellationToken ct)
    {
        try
        {
            if (postWait > 0) await Task.Delay(TimeSpan.FromSeconds(postWait), ct);
            await FireAsync(next, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteAsync(Cue cue, Running run, CancellationToken ct)
    {
        Ui.Post(() => cue.Error = null);
        switch (cue)
        {
            case AudioCue a:
                if (audio is null) throw new InvalidOperationException("Audio output is not available.");
                var player = audio.Play(Show.ResolveMedia(a.FilePath),
                    new PlaybackSettings(a.VolumeDb, a.FadeIn, a.FadeOut, a.Loop, a.StartTrim, a.EndTrim), a.OutputDevice);
                run.Players.Add(player);
                await using (ct.Register(() => player.Stop(run.StopFade)))
                    await player.Completed;
                ct.ThrowIfCancellationRequested();
                break;

            case FadeCue f:
                var targets = PlayersOf(f.Target).ToList();
                foreach (var p in targets) p.FadeTo(f.TargetVolumeDb, f.FadeTime, f.StopAtEnd);
                await Task.Delay(TimeSpan.FromSeconds(f.FadeTime), ct);
                if (f.StopAtEnd && f.Target is not null) StopTarget(f.Target, 0);
                break;

            case StopCue s:
                if (s.Target is null)
                {
                    foreach (var r in _running.Values.Where(r => r != run)) r.Stop(s.FadeTime);
                }
                else StopTarget(s.Target, s.FadeTime);
                if (s.FadeTime > 0) await Task.Delay(TimeSpan.FromSeconds(s.FadeTime), ct);
                break;

            case WaitCue w:
                await Task.Delay(TimeSpan.FromSeconds(w.WaitTime), ct);
                break;

            case GroupCue g:
                await Task.WhenAll(g.Children.Select(c => FireChildAsync(c, ct)));
                break;

            case ObsCue o:
                await connections.RunAsync(o, ct);
                break;

            case LightCue lc:
                await connections.RunAsync(lc, ct);
                break;

            case SongCue sc:
                await connections.RunAsync(sc, ct);
                break;

            case AtemCue at:
                connections.Run(at);
                break;

            case MemoCue:
                break;
        }
    }

    // Group children fire together; their own continue modes are ignored inside a group.
    private Task FireChildAsync(Cue child, CancellationToken ct) => FireAsync(child, ct, chain: false);

    /// <summary>Stops one cue and everything inside it.</summary>
    public void Stop(Cue target, double fade = 0) => StopTarget(target, fade);

    private void StopTarget(Cue target, double fade)
    {
        foreach (var c in Subtree(target))
            if (_running.TryGetValue(c.Id, out var r)) r.Stop(fade);
    }

    private IEnumerable<AudioPlayer> PlayersOf(Cue? target)
    {
        if (target is null) return _running.Values.SelectMany(r => r.Players);
        return Subtree(target).SelectMany(c => _running.TryGetValue(c.Id, out var r) ? r.Players : []);
    }

    private static IEnumerable<Cue> Subtree(Cue c)
    {
        yield return c;
        if (c is GroupCue g)
            foreach (var child in g.Children.SelectMany(Subtree))
                yield return child;
    }

    /// <summary>Copies elapsed time and progress into running cues. Call it from a UI timer.</summary>
    public void UpdateProgress()
    {
        foreach (var r in _running.Values)
        {
            var e = r.Clock.Elapsed.TotalSeconds;
            var cue = r.Cue;
            cue.Elapsed = e;
            cue.Progress = cue.Duration is { } d && d > 0 ? Math.Clamp(e / d, 0, 1) : 0;
        }
    }

    private static void SetState(Cue cue, CueState state) => Ui.Post(() =>
    {
        cue.State = state;
        if (state != CueState.Running) { cue.Progress = state == CueState.Done ? 1 : 0; }
    });

    private sealed class Running(Cue cue, CancellationTokenSource cts)
    {
        public Cue Cue { get; } = cue;
        public CancellationTokenSource Cts { get; } = cts;
        public Stopwatch Clock { get; } = new();
        public ConcurrentBag<AudioPlayer> Players { get; } = [];
        public double StopFade { get; private set; }

        public void Stop(double fade)
        {
            StopFade = fade;
            foreach (var p in Players) p.Stop(fade);
            Cts.Cancel();
        }
    }
}
