using Dorbit.ShareUSB.Core;

internal static class PauseChecks
{
    public static async Task RunAsync(Action<bool, string> check, CancellationToken ct)
    {
        var credentials = new DeviceCredentials("retained-password");
        var runs = 0; var detached = 0; var active = 0; var maxActive = 0;
        Action<string>? oldStatus = null;
        var messages = new List<string>();
        await using var connection = new PausableDeviceConnection(async (token, status) =>
        {
            oldStatus = status;
            Interlocked.Increment(ref runs);
            maxActive = Math.Max(maxActive, Interlocked.Increment(ref active));
            check(credentials.Authorize(DeviceCredentials.Headers("retained-password")).Status == 200, "Receiver run retains the same password");
            status("Connected");
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Decrement(ref active); Interlocked.Increment(ref detached); }
        }) { StatusChanged = messages.Add };
        await connection.ResumeAsync(ct);
        await connection.ResumeAsync(ct);
        check(runs == 1, "Repeated Resume does not create duplicate receiver connections");
        await connection.PauseAsync();
        check(connection.Completion.IsCompleted && detached == 1 && active == 0, "Pause waits for detach before returning");
        var before = messages.Count; oldStatus!("stale reconnect");
        check(messages.Count == before, "Paused receiver ignores stale callbacks");
        await connection.ResumeAsync(ct);
        check(runs == 2 && maxActive == 1, "Resume starts one fresh attachment after pause");
        await connection.DisposeAsync();
        check(detached == 2 && active == 0, "Removing receiver detaches its resumed connection");
        try { await connection.ResumeAsync(ct); check(false, "Disposed receiver rejects Resume"); }
        catch (ObjectDisposedException) { check(true, "Disposed receiver rejects Resume"); }
    }
}
