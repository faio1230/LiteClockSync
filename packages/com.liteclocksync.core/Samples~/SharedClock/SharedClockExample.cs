using System;
using System.Net;
using LiteClockSync;
using UnityEngine;

// Add this component to a GameObject. Use a host's LAN IPv4 address on clients.
public sealed class SharedClockExample : MonoBehaviour
{
    public bool RunAsHost;
    public string HostAddress = "127.0.0.1";
    public int Port = LiteClockSyncHost.DefaultPort;
    private LiteClockSyncHost host;
    private LiteClockSyncClient client;
    private bool previousRunInBackground;

    private void OnEnable()
    {
        previousRunInBackground = Application.runInBackground;
        Application.runInBackground = true;
        try
        {
            if (RunAsHost) host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Any, Port));
            else client = LiteClockSyncClient.Connect(new IPEndPoint(IPAddress.Parse(HostAddress), Port));
        }
        catch (Exception ex) { Debug.LogException(ex, this); enabled = false; }
    }

    private void Update()
    {
        var completion = host != null ? host.Completion : client != null ? client.Completion : null;
        if (completion != null && completion.IsFaulted)
        { Debug.LogException(completion.Exception, this); enabled = false; return; }
        if (client != null && client.Clock.Status.State != SyncState.Synchronized) return;
        try
        {
            double seconds = host != null ? host.Now : client.Clock.Now;
            // Shared phase; this does not synchronize display refresh or audio hardware.
            transform.localRotation = Quaternion.Euler(0, (float)((seconds % 4) * 90), 0);
        }
        catch (InvalidOperationException) { /* New host session: wait for reacquisition. */ }
    }

    private async void OnDisable()
    {
        var oldHost = host; var oldClient = client;
        host = null; client = null;
        oldHost?.Dispose(); oldClient?.Dispose();
        Application.runInBackground = previousRunInBackground;
        try
        {
            if (oldHost != null) await oldHost.Completion;
            if (oldClient != null) await oldClient.Completion;
        }
        catch (Exception ex) { Debug.LogException(ex); }
    }
}
