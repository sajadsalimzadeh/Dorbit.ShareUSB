using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Dorbit.ShareUSB.Core;

public static class RemoteDevices
{
    public static async Task<IReadOnlyList<UsbDevice>> QueryAsync(int localPort, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var tcp = new TcpClient(); await tcp.ConnectAsync("127.0.0.1", localPort, timeout.Token);
        var stream = tcp.GetStream(); await stream.WriteAsync(new byte[] { 1, 17, 128, 5, 0, 0, 0, 0 }, timeout.Token);
        var header = new byte[12]; await stream.ReadExactlyAsync(header, timeout.Token);
        if (BinaryPrimitives.ReadUInt16BigEndian(header) != 0x0111 || BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) != 5
            || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) != 0) throw new IOException("Device list request failed.");
        var count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
        if (count > 1024) throw new InvalidDataException("Invalid device list.");
        var devices = new List<UsbDevice>();
        for (var i = 0; i < count; i++)
        {
            var bytes = new byte[312]; await stream.ReadExactlyAsync(bytes, timeout.Token);
            var busId = Encoding.ASCII.GetString(bytes, 256, 32).TrimEnd('\0');
            var vendor = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(300));
            var product = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(302));
            var interfaces = new byte[bytes[311] * 4]; await stream.ReadExactlyAsync(interfaces, timeout.Token);
            devices.Add(new(busId, $"USB {vendor:x4}:{product:x4}"));
        }
        return devices;
    }
}
