using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CueDeck.Core.Model;

namespace CueDeck.Core.Control;

/// <summary>Live OBS and ATEM links for the loaded show.</summary>
public sealed class Connections : IAsyncDisposable
{
    public ObservableCollection<ObsClient> Obs { get; } = [];
    public ObservableCollection<AtemClient> Atem { get; } = [];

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
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var o in Obs) await o.DisposeAsync();
        foreach (var a in Atem) await a.DisposeAsync();
        Obs.Clear();
        Atem.Clear();
    }
}
