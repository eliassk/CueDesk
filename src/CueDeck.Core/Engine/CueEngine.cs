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
    // Actions each running preset cue built, so a stop or fade on the cue reaches them.
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<Cue>> _expanded = new();
    private CancellationTokenSource _all = new();

    public Show Show { get; set; } = new();

    public event Action<Cue, Exception>? CueFailed;

    public bool IsAnythingRunning => !_running.IsEmpty;

    /// <summary>Fires the cue and whatever its continue mode chains after it.</summary>
    public void Go(Cue cue) => _ = FireAsync(cue, _all.Token);

    /// <summary>Fires the cue with its audio starting part-way in.</summary>
    public void GoFrom(Cue cue, double seconds) => _ = FireAsync(cue, _all.Token, startAt: Math.Max(0, seconds));

    /// <summary>
    /// Moves the cue's playing audio to a position in seconds. Zero restarts it. Chained cues do not fire again.
    /// Returns false when the cue plays nothing.
    /// </summary>
    public bool Seek(Cue cue, double seconds)
    {
        seconds = Math.Max(0, seconds);
        if (cue.Duration is { } d) seconds = Math.Min(seconds, d);
        var runs = Subtree(cue).Select(c => _running.GetValueOrDefault(c.Id)).OfType<Running>().ToList();
        if (runs.All(r => r.Players.IsEmpty)) return false;
        foreach (var r in runs)
        {
            foreach (var p in r.Players) p.SeekTo(seconds);
            r.MoveClock(seconds);
        }
        return true;
    }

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
        if (idx < 0) return null;
        for (var k = idx + 1; k < flatRows.Count; k++)
            if (!Show.IsSkipped(flatRows[k])) return flatRows[k];
        return null;
    }

    /// <summary>The cues one GO plays: the entry cue and everything chained after it. Groups stand for their children.</summary>
    public IReadOnlyList<Cue> CuesOnGo(Cue cue)
    {
        cue = EntryCue(cue);
        if (Show.ContainerOf(cue) is not { } list) return [cue];
        var fired = new List<Cue> { cue };
        for (var i = list.IndexOf(cue); list[i].Continue != ContinueMode.DoNotContinue && i + 1 < list.Count; i++)
            fired.Add(list[i + 1]);
        return fired.Where(c => !Show.IsSkipped(c)).ToList();
    }

    /// <summary>The cue GO actually fires: the first child of a step-through group that is not switched off, else the cue itself.</summary>
    public static Cue EntryCue(Cue cue) =>
        cue is GroupCue { Mode: GroupMode.StepThrough, Children.Count: > 0 } g
            ? EntryCue(g.Children.FirstOrDefault(c => !c.Disabled) ?? g.Children[0])
            : cue;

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

    /// <summary>Runs one cue. Returns the error when its action failed, else null.</summary>
    private async Task<Exception?> FireAsync(Cue cue, CancellationToken showToken, bool chain = true, Running? parent = null, double startAt = 0)
    {
        if (Show.IsSkipped(cue))
        {
            // A switched-off cue does nothing, but the cues chained after it MUST still play.
            if (chain && cue.Continue != ContinueMode.DoNotContinue && NextSibling(cue) is { } after && !showToken.IsCancellationRequested)
                await FireAsync(after, showToken);
            return null;
        }

        var run = new Running(cue, CancellationTokenSource.CreateLinkedTokenSource(showToken), parent, startAt);
        Exception? failure = null;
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
            failure = ex;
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
        return failure;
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
                    new PlaybackSettings(a.VolumeDb, a.FadeIn, a.FadeOut, a.Loop, a.StartTrim, a.EndTrim), a.OutputDevice, run.StartAt);
                run.Players.Add(player);
                await using (ct.Register(() => player.Stop(run.StopFade)))
                    await player.Completed;
                ct.ThrowIfCancellationRequested();
                break;

            case PlaylistCue p:
                await PlayFolderAsync(p, run, ct);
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
                    foreach (var r in _running.Values.Where(r => r.Root != run.Root)) r.Stop(s.FadeTime);
                }
                else StopTarget(s.Target, s.FadeTime);
                if (s.FadeTime > 0) await Task.Delay(TimeSpan.FromSeconds(s.FadeTime), ct);
                break;

            case WaitCue w:
                await Task.Delay(TimeSpan.FromSeconds(w.WaitTime), ct);
                break;

            case GroupCue g:
                await Task.WhenAll(g.Children.Select(c => FireChildAsync(c, run, ct)));
                break;

            case PresetCue pc:
                var actions = PresetExpander.Expand(Show, pc);
                _expanded[pc.Id] = actions;
                try
                {
                    var results = await Task.WhenAll(actions.Select(c => FireChildAsync(c, run, ct)));
                    ct.ThrowIfCancellationRequested();
                    // The actions have no row of their own, so the preset cue MUST show their error.
                    if (results.FirstOrDefault(r => r is not null) is { } failed) throw new InvalidOperationException(failed.Message, failed);
                }
                finally
                {
                    _expanded.TryRemove(new KeyValuePair<Guid, IReadOnlyList<Cue>>(pc.Id, actions));
                }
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

    private async Task PlayFolderAsync(PlaylistCue cue, Running run, CancellationToken ct)
    {
        if (audio is null) throw new InvalidOperationException("Audio output is not available.");
        if (string.IsNullOrEmpty(cue.Folder)) throw new InvalidOperationException("Choose a folder first.");
        var folder = Show.ResolveMedia(cue.Folder);
        var tracks = AudioFiles.InFolder(folder).ToArray();
        if (tracks.Length == 0) throw new InvalidOperationException($"No audio files in {folder}.");
        if (cue.Shuffle) Random.Shared.Shuffle(tracks);

        try
        {
            AudioPlayer? last = null;
            var failed = 0;
            for (var i = 0; ;)
            {
                var step = 1;
                try
                {
                    var settings = new PlaybackSettings(cue.VolumeDb, last is null ? cue.FadeIn : 0, 0, false, 0, 0);
                    var player = audio.Play(tracks[i], settings, cue.OutputDevice, last is null ? run.StartAt : 0, last);
                    failed = 0;
                    run.TrackStep = 0;
                    run.Players.Clear();
                    run.Players.Add(player);
                    run.MoveClock(last is null ? run.StartAt : 0);
                    last = player;
                    var title = Path.GetFileNameWithoutExtension(tracks[i]);
                    Ui.Post(() => { cue.NowPlaying = title; cue.TrackLength = player.Length; });
                    await using (ct.Register(() => player.Stop(run.StopFade)))
                        await player.Completed;
                    ct.ThrowIfCancellationRequested();
                    if (player.WasStopped) return;
                    if (run.TrackStep != 0) step = run.TrackStep;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One bad file MUST NOT end the music. A folder of only bad files fails.
                    if (++failed >= tracks.Length) throw;
                }

                i += step;
                if (i < 0) i = cue.Loop ? tracks.Length - 1 : 0;
                if (i < tracks.Length) continue;
                if (!cue.Loop) return;
                i = 0;
                if (cue.Shuffle) Random.Shared.Shuffle(tracks);
            }
        }
        finally
        {
            Ui.Post(() => { cue.NowPlaying = null; cue.TrackLength = null; });
        }
    }

    /// <summary>Moves a playing playlist by whole tracks: 1 next, -1 previous.</summary>
    public void SkipTrack(Cue cue, int step)
    {
        foreach (var r in Subtree(cue).Select(c => _running.GetValueOrDefault(c.Id)).OfType<Running>().Where(r => r.Cue is PlaylistCue))
        {
            r.TrackStep = step;
            foreach (var p in r.Players) p.Cut();
        }
    }

    // Group children fire together; their own continue modes are ignored inside a group.
    private Task<Exception?> FireChildAsync(Cue child, Running parent, CancellationToken ct) => FireAsync(child, ct, chain: false, parent, parent.StartAt);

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

    private IEnumerable<Cue> Subtree(Cue c)
    {
        yield return c;
        if (c is PresetCue && _expanded.TryGetValue(c.Id, out var actions))
            foreach (var a in actions.SelectMany(Subtree))
                yield return a;
        if (c is GroupCue g)
            foreach (var child in g.Children.SelectMany(Subtree))
                yield return child;
    }

    /// <summary>Copies elapsed time and progress into running cues. Call it from a UI timer.</summary>
    public void UpdateProgress()
    {
        foreach (var r in _running.Values)
        {
            var e = r.Elapsed;
            var cue = r.Cue;
            cue.CanSeek = PlayersOf(cue).Any();
            cue.Elapsed = e;
            cue.Progress = cue.Duration is { } d && d > 0 ? Math.Clamp(e / d, 0, 1) : 0;
        }
    }

    private static void SetState(Cue cue, CueState state) => Ui.Post(() =>
    {
        cue.State = state;
        if (state != CueState.Running) { cue.Progress = state == CueState.Done ? 1 : 0; }
    });

    private sealed class Running(Cue cue, CancellationTokenSource cts, Running? parent, double startAt)
    {
        private double _offset = startAt;

        /// <summary>Position the audio starts from, in seconds.</summary>
        public double StartAt { get; } = startAt;
        public double Elapsed => _offset + Clock.Elapsed.TotalSeconds;

        public void MoveClock(double seconds)
        {
            _offset = seconds;
            Clock.Restart();
        }

        /// <summary>The outermost cue of this firing. "Stop everything" spares cues fired together with it.</summary>
        public Running Root => parent?.Root ?? this;
        public Cue Cue { get; } = cue;
        public CancellationTokenSource Cts { get; } = cts;
        public Stopwatch Clock { get; } = new();
        public ConcurrentBag<AudioPlayer> Players { get; } = [];
        public double StopFade { get; private set; }
        /// <summary>Tracks to move by when the current one is cut. Zero means it ended by itself.</summary>
        public volatile int TrackStep;

        public void Stop(double fade)
        {
            StopFade = fade;
            foreach (var p in Players) p.Stop(fade);
            Cts.Cancel();
        }
    }
}
