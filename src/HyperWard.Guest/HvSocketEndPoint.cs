using System.Net;
using System.Net.Sockets;

namespace HyperWard.Guest;

/// <summary>
/// An AF_HYPERV endpoint: SOCKADDR_HV { ADDRESS_FAMILY Family; USHORT Reserved; GUID VmId; GUID ServiceId; }.
/// AF_HYPERV (34) and HV_PROTOCOL_RAW (1) are from the Windows SDK's ws2def.h and hvsocket.h.
/// </summary>
public sealed class HvSocketEndPoint(Guid vmId, Guid serviceId) : EndPoint
{
    /// <summary>AF_HYPERV.</summary>
    public const AddressFamily HyperV = (AddressFamily)34;

    /// <summary>HV_PROTOCOL_RAW.</summary>
    public const ProtocolType RawProtocol = (ProtocolType)1;

    /// <summary>HV_GUID_PARENT: inside a VM, listening on it accepts connections from the VM's host only.</summary>
    public static readonly Guid Parent = new("a42e7cda-d03f-480c-9cc2-a4de20abb878");

    /// <summary>HV_GUID_WILDCARD: accept connections from all partitions.</summary>
    public static readonly Guid Wildcard = Guid.Empty;

    private const int Size = 36;

    /// <summary>The partition: a VM's id, or one of the special GUIDs.</summary>
    public Guid VmId { get; } = vmId;

    /// <summary>The service id registered under the host's GuestCommunicationServices key.</summary>
    public Guid ServiceId { get; } = serviceId;

    /// <inheritdoc />
    public override AddressFamily AddressFamily => HyperV;

    /// <inheritdoc />
    public override SocketAddress Serialize()
    {
        // The constructor writes Family at offset 0; Reserved (2..3) stays zero.
        var address = new SocketAddress(HyperV, Size);
        var span = address.Buffer.Span;
        VmId.TryWriteBytes(span[4..20]);
        ServiceId.TryWriteBytes(span[20..36]);
        return address;
    }

    /// <inheritdoc />
    public override EndPoint Create(SocketAddress socketAddress)
    {
        var span = socketAddress.Buffer.Span;
        return span.Length < Size
            ? new HvSocketEndPoint(Guid.Empty, Guid.Empty)
            : new HvSocketEndPoint(new Guid(span[4..20]), new Guid(span[20..36]));
    }

    /// <inheritdoc />
    public override string ToString() => $"hv:{VmId}/{ServiceId}";
}
