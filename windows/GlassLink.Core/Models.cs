namespace GlassLink;

public sealed class PairedDevice
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Os { get; set; }
    public required string Key { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public DateTime PairedAt { get; set; }
    public DateTime? LastSeen { get; set; }
}

public sealed record NearbyDevice(string Id, string Name, string Os, string Host, int Port, DateTime Seen);

public sealed record PeerStatus(
    double Cpu, double MemUsed, double MemTotal, double? Battery, bool Charging,
    double? Fan, double? Temp, double? Gpu, double Down, double Up, DateTime At);

public sealed record ClipItem(string Id, bool Incoming, string Device, string? Text, byte[]? Png, DateTime At);

public enum TransferState { Waiting, Active, Done, Failed }

public sealed class Transfer
{
    public Guid Id { get; init; }
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public long Done { get; set; }
    public bool Incoming { get; init; }
    public string Device { get; init; } = "";
    public TransferState State { get; set; }
    public string? SavedPath { get; set; }
    public string? Error { get; set; }
    public double Fraction => Size > 0 ? Math.Min(1, (double)Done / Size) : (State == TransferState.Active ? 0 : 1);
}

public enum PairingPhase { Idle, Connecting, Confirm, Waiting, Done, Failed }

public sealed record PairingState(PairingPhase Phase, string? Device = null, string? Code = null, bool Incoming = false, string? Message = null)
{
    public static readonly PairingState Idle = new(PairingPhase.Idle);
}

/// <summary>This computer's status, sent to paired devices every few seconds.</summary>
public interface IStatusProvider
{
    PeerStatus Sample();
}

public sealed class LinkOptions
{
    public required string Os { get; init; }
    public required string DeviceName { get; init; }
    public required string DataDirectory { get; init; }
    public required string ReceivedFilesDirectory { get; init; }
    public required IStatusProvider Status { get; init; }
    public IKeyProtector KeyProtector { get; init; } = new PlainKeyProtector();
    public int LinkPort { get; init; } = 47812;
    public int BeaconPort { get; init; } = 47813;
    public bool AutoAcceptPairing { get; init; }
    public Action<string>? Log { get; init; }
}
