using System.Text.Json;
using Dorbit.ShareUSB.Core.Platform;

namespace Dorbit.ShareUSB.Core;

public sealed record SharedUsbDevice(string Id, string Description, bool RequiresAuthentication, bool Connected, bool Available, bool Paused = false);
public sealed record StoredUsbShare(string Id, string Description, DeviceCredentialState Credentials, bool Paused = false);
public sealed record ShareAdmission(int Status, SharedDeviceLease? Lease = null);

public sealed class SharedDeviceRegistry
{
    private sealed class Entry(StoredUsbShare share, int upstreamPort)
    {
        public StoredUsbShare Share = share;
        public DeviceCredentials Credentials = DeviceCredentials.Restore(share.Credentials);
        public UsbIpGateway Gateway = new(share.Id, 0, upstreamPort);
        public SharedDeviceLease? Active;
    }
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly string? path;
    private readonly int upstreamPort;
    private bool ready;
    public event Action? Changed;
    public bool BackendReady { get { lock (gate) return ready; } }
    public SharedDeviceRegistry(string? path = null, int upstreamPort = 3240, bool backendReady = true)
    {
        this.path = path is null ? null : Path.GetFullPath(path); this.upstreamPort = upstreamPort; ready = backendReady;
        if (this.path is not null && File.Exists(this.path))
        {
            var saved = JsonSerializer.Deserialize<StoredUsbShare[]>(File.ReadAllText(this.path)) ?? throw new InvalidDataException("Invalid shared device list.");
            foreach (var item in saved) { ValidateId(item.Id); entries.Add(item.Id, new Entry(item, upstreamPort)); }
        }
    }
    public SharedUsbDevice[] List()
    {
        lock (gate) return entries.Values.Select(e => new SharedUsbDevice(e.Share.Id, e.Share.Description,
            e.Credentials.RequiresAuthentication, e.Active is not null, ready && !e.Share.Paused, e.Share.Paused)).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();
    }
    public void Reload()
    {
        if (path is null || !File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var saved = JsonSerializer.Deserialize<StoredUsbShare[]>(stream) ?? throw new InvalidDataException("Invalid shared device list.");
        var replacement = saved.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var share in saved) { ValidateId(share.Id); _ = DeviceCredentials.Restore(share.Credentials); }
        var stopped = new List<SharedDeviceLease>(); var changed = false;
        lock (gate)
        {
            foreach (var id in entries.Keys.Where(id => !replacement.ContainsKey(id)).ToArray())
            { if (entries[id].Active is { } active) stopped.Add(active); entries.Remove(id); changed = true; }
            foreach (var share in saved)
            {
                if (!entries.TryGetValue(share.Id, out var entry)) { entries.Add(share.Id, new Entry(share, upstreamPort)); changed = true; }
                else if (entry.Share != share)
                {
                    if ((entry.Share.Credentials != share.Credentials || share.Paused) && entry.Active is { } active) stopped.Add(active);
                    entry.Share = share; entry.Credentials = DeviceCredentials.Restore(share.Credentials); changed = true;
                }
            }
        }
        foreach (var active in stopped) active.Stop(); if (changed) Changed?.Invoke();
    }
    public void Add(UsbDevice device, DeviceCredentials credentials)
    {
        ValidateId(device.BusId);
        lock (gate)
        {
            if (entries.ContainsKey(device.BusId)) throw new ArgumentException("This device is already in the shared list. Edit its credentials or remove it first.");
            var entry = new Entry(new(device.BusId, device.Description, credentials.Export()), upstreamPort);
            Save(entries.Values.Select(e => e.Share).Append(entry.Share)); entries.Add(device.BusId, entry);
        }
        Changed?.Invoke();
    }
    public void ChangeCredentials(string id, DeviceCredentials credentials)
    {
        SharedDeviceLease? active;
        lock (gate)
        {
            var entry = entries.GetValueOrDefault(id) ?? throw new ArgumentException("Device is no longer shared.");
            var next = entry.Share with { Credentials = credentials.Export() };
            Save(entries.Values.Select(e => e == entry ? next : e.Share));
            entry.Share = next; entry.Credentials = credentials; active = entry.Active;
        }
        active?.Stop(); Changed?.Invoke();
    }
    public void Remove(string id)
    {
        SharedDeviceLease? active;
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry)) return;
            Save(entries.Values.Where(e => e != entry).Select(e => e.Share));
            entries.Remove(id); active = entry.Active;
        }
        active?.Stop(); Changed?.Invoke();
    }
    public void SetPaused(string id, bool paused)
    {
        SharedDeviceLease? active;
        lock (gate)
        {
            var entry = entries.GetValueOrDefault(id) ?? throw new ArgumentException("Device is no longer shared.");
            if (entry.Share.Paused == paused) return;
            var next = entry.Share with { Paused = paused };
            Save(entries.Values.Select(e => e == entry ? next : e.Share));
            entry.Share = next; active = paused ? entry.Active : null;
        }
        active?.Stop(); Changed?.Invoke();
    }
    public void SetBackendReady(bool value)
    {
        SharedDeviceLease[] active;
        lock (gate) { ready = value; active = value ? [] : entries.Values.Select(e => e.Active).OfType<SharedDeviceLease>().ToArray(); }
        foreach (var lease in active) lease.Stop(); Changed?.Invoke();
    }
    public int CheckAccess(string id, IReadOnlyDictionary<string, string> headers)
    { lock (gate) return Access(entries.GetValueOrDefault(id), headers); }
    private int Access(Entry? entry, IReadOnlyDictionary<string, string> headers) => entry is null ? 404 : !ready || entry.Share.Paused ? 503
        : entry.Credentials.Authorize(headers).Status != 200 ? 401 : entry.Active is not null ? 409 : 200;
    public ShareAdmission TryOpen(string id, IReadOnlyDictionary<string, string> headers)
    {
        ShareAdmission admission;
        lock (gate)
        {
            var entry = entries.GetValueOrDefault(id); var status = Access(entry, headers);
            if (status != 200) return new(status);
            var lease = new SharedDeviceLease(entry!.Gateway, Release);
            entry.Active = lease; admission = new(200, lease);
            void Release(SharedDeviceLease disposed)
            {
                lock (gate) { if (entry.Active == disposed) entry.Active = null; }
                Changed?.Invoke();
            }
        }
        Changed?.Invoke(); return admission;
    }
    public void Disconnect(string id)
    {
        SharedDeviceLease? active; lock (gate) active = entries.GetValueOrDefault(id)?.Active;
        active?.Stop();
    }
    public void DisconnectAll()
    {
        SharedDeviceLease[] active; lock (gate) active = entries.Values.Select(e => e.Active).OfType<SharedDeviceLease>().ToArray();
        foreach (var lease in active) lease.Stop();
    }
    private void Save(IEnumerable<StoredUsbShare> shares)
    {
        if (path is null) return;
        SecureConfiguration.Write(path, shares.ToArray());
    }
    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 31 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '.'))
            throw new ArgumentException("Invalid USB bus ID.");
    }
}

public sealed class SharedDeviceLease(UsbIpGateway gateway, Action<SharedDeviceLease> released) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private int disposed;
    public CancellationToken CancellationToken => stop.Token;
    public Task ServeAsync(Stream stream, CancellationToken ct) => gateway.HandleAsync(stream, ct);
    public void Stop() => stop.Cancel();
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) { Stop(); released(this); } }
}
