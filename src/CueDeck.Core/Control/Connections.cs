using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CueDeck.Core.Model;

namespace CueDeck.Core.Control;

/// <summary>Live OBS and ATEM links for the loaded show.</summary>
public sealed class Connections : IAsyncDisposable
{
    public ObservableCollection<ObsClient> Obs { get; } = [];
    public ObservableCollection<AtemClient> Atem { get; } = [];
    public ObservableCollection<SongPresentationClient> Songs { get; } = [];
    public ObservableCollection<QuickQClient> Lights { get; } = [];

    /// <summary>Drops all links and connects to everything the show lists.</summary>
    public async Task ApplyAsync(Show show)
    {
        await DisposeAsync();
        foreach (var c in show.ObsConnections)
        {
            var client = new ObsClient(c.Name, c.Host, c.Port, c.Password);
            Obs.Add(client);
            client.Start();
        }
        foreach (var c in show.AtemConnections)
        {
            var client = new AtemClient(c.Name, c.Host);
            Atem.Add(client);
            client.Start();
        }
        foreach (var c in show.SongConnections)
        {
            var client = new SongPresentationClient(c.Name, c.Host, c.Port);
            Songs.Add(client);
            client.Start();
        }
        foreach (var c in show.LightConnections)
            Lights.Add(new QuickQClient(c.Name, c.Host, c.Protocol));
    }

    public Task RunAsync(LightCue cue, CancellationToken ct)
    {
        var q = (string.IsNullOrEmpty(cue.Connection) && Lights.Count == 1 ? Lights[0] : Lights.FirstOrDefault(l => l.Name == cue.Connection))
                ?? throw new InvalidOperationException($"No QuickQ connection named \"{cue.Connection}\".");
        return q.RunAsync(cue, ct);
    }

    public async Task RunAsync(SongCue cue, CancellationToken ct)
    {
        var sp = (string.IsNullOrEmpty(cue.Connection) && Songs.Count == 1 ? Songs[0] : Songs.FirstOrDefault(s => s.Name == cue.Connection))
                 ?? throw new InvalidOperationException($"No SongPresentation connection named \"{cue.Connection}\".");
        switch (cue.Action)
        {
            case SongAction.ShowSong:
                if (string.IsNullOrEmpty(cue.SongId)) throw new InvalidOperationException("Pick a song first.");
                await sp.SendAsync("setLive", new() { ["songId"] = cue.SongId, ["slideIndex"] = cue.Slide }, ct);
                break;
            case SongAction.GoToNumber:
                await sp.SendAsync("goNumber", new() { ["collectionKey"] = cue.Collection, ["number"] = cue.SongNumber }, ct);
                break;
            case SongAction.NextSlide: await sp.SendAsync("step", new() { ["delta"] = 1 }, ct); break;
            case SongAction.PreviousSlide: await sp.SendAsync("step", new() { ["delta"] = -1 }, ct); break;
            case SongAction.NextSetlistSong: await sp.SendAsync("setlistStep", new() { ["delta"] = 1 }, ct); break;
            case SongAction.PreviousSetlistSong: await sp.SendAsync("setlistStep", new() { ["delta"] = -1 }, ct); break;
            case SongAction.LoadSetlist:
                var id = sp.SetlistId(cue.SetlistName) ?? throw new InvalidOperationException($"No setlist named \"{cue.SetlistName}\".");
                await sp.SendAsync("setlistLoad", new() { ["id"] = id }, ct);
                break;
            case SongAction.Blank: await sp.SendAsync("blank", new() { ["value"] = true }, ct); break;
            case SongAction.Unblank: await sp.SendAsync("blank", new() { ["value"] = false }, ct); break;
            case SongAction.Clear: await sp.SendAsync("clear", null, ct); break;
        }
    }

    public async Task RunAsync(ObsCue cue, CancellationToken ct)
    {
        var obs = Obs.FirstOrDefault(o => o.Name == cue.Connection)
                  ?? throw new InvalidOperationException($"No OBS connection named \"{cue.Connection}\".");
        switch (cue.Action)
        {
            case ObsAction.SetProgramScene:
                await obs.RequestAsync("SetCurrentProgramScene", new() { ["sceneName"] = cue.SceneName }, ct);
                break;
            case ObsAction.SetPreviewScene:
                await obs.RequestAsync("SetCurrentPreviewScene", new() { ["sceneName"] = cue.SceneName }, ct);
                break;
            case ObsAction.StudioTransition:
                await obs.RequestAsync("TriggerStudioModeTransition", null, ct);
                break;
            case ObsAction.ShowSource or ObsAction.HideSource:
                var item = await obs.RequestAsync("GetSceneItemId",
                    new() { ["sceneName"] = cue.SceneName, ["sourceName"] = cue.SourceName }, ct);
                await obs.RequestAsync("SetSceneItemEnabled", new()
                {
                    ["sceneName"] = cue.SceneName,
                    ["sceneItemId"] = item!["sceneItemId"]!.GetValue<int>(),
                    ["sceneItemEnabled"] = cue.Action == ObsAction.ShowSource,
                }, ct);
                break;
            case ObsAction.MuteInput or ObsAction.UnmuteInput:
                await obs.RequestAsync("SetInputMute",
                    new() { ["inputName"] = cue.SourceName, ["inputMuted"] = cue.Action == ObsAction.MuteInput }, ct);
                break;
            case ObsAction.SetInputVolume:
                await obs.RequestAsync("SetInputVolume",
                    new() { ["inputName"] = cue.SourceName, ["inputVolumeDb"] = cue.VolumeDb }, ct);
                break;
            case ObsAction.RestartMedia: await obs.MediaAsync(cue.SourceName, "RESTART", ct); break;
            case ObsAction.PlayMedia: await obs.MediaAsync(cue.SourceName, "PLAY", ct); break;
            case ObsAction.PauseMedia: await obs.MediaAsync(cue.SourceName, "PAUSE", ct); break;
            case ObsAction.SeekMedia: await obs.SeekMediaAsync(cue.SourceName, cue.MediaTime, ct); break;
            case ObsAction.StartStream: await obs.RequestAsync("StartStream", null, ct); break;
            case ObsAction.StopStream: await obs.RequestAsync("StopStream", null, ct); break;
            case ObsAction.StartRecord: await obs.RequestAsync("StartRecord", null, ct); break;
            case ObsAction.StopRecord: await obs.RequestAsync("StopRecord", null, ct); break;
        }
    }

    public void Run(AtemCue cue)
    {
        var atem = (string.IsNullOrEmpty(cue.Connection) && Atem.Count == 1 ? Atem[0] : Atem.FirstOrDefault(a => a.Name == cue.Connection))
                   ?? throw new InvalidOperationException($"No ATEM connection named \"{cue.Connection}\".");
        switch (cue.Action)
        {
            case AtemAction.CutToProgram: atem.SetProgram(cue.Source, cue.MixEffect); break;
            case AtemAction.SetPreview: atem.SetPreview(cue.Source, cue.MixEffect); break;
            case AtemAction.Cut: atem.Cut(cue.MixEffect); break;
            case AtemAction.Auto: atem.Auto(cue.MixEffect); break;
            case AtemAction.SetAux: atem.SetAux(Math.Max(1, cue.Aux) - 1, cue.Source); break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var o in Obs) await o.DisposeAsync();
        foreach (var a in Atem) await a.DisposeAsync();
        foreach (var s in Songs) await s.DisposeAsync();
        Obs.Clear();
        Atem.Clear();
        Songs.Clear();
        foreach (var l in Lights) l.Dispose();
        Lights.Clear();
    }
}
