using System.Buffers.Binary;
using HyperWard.Core;

namespace HyperWard.Wmi;

/// <summary>
/// A VM's screen thumbnail. Written from Microsoft's GetVirtualSystemThumbnailImage page (Msvm_VirtualSystemManagementService):
/// inputs TargetSystem (a reference to the VM's Msvm_VirtualSystemSettingData; it may also be a snapshot's), WidthPixels and
/// HeightPixels (uint16); output ImageData (uint8[], raw RGB 565); return 0, or 4096 for a job. On a host (2026-12-12) a running
/// VM's ImageData was the pixels behind a 4-byte big-endian count of the whole array, and an Off VM returned 32775. The
/// unverified points: the byte order of a pixel (little-endian is assumed, as the page's VBScript sample reads it), how a size of a different aspect ratio is scaled, whether ImageData is on the job's output when the
/// call returns 4096, and the Job path. NativeCim's MiInstance decodes MiType.UInt8Array to byte[]; if ImageData still reads as null this refuses with
/// BackendFailure rather than return an empty image.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public ThumbnailRaw GetThumbnail(Guid vmId, int width, int height) => WithVm(vmId, (app, session, _, service) =>
    {
        // The caller has checked the limits; uint16 is the parameter type, so refuse anything it cannot hold.
        if (width is < 1 or > ushort.MaxValue || height is < 1 or > ushort.MaxValue)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A thumbnail size is 1 to 65535 pixels each way.");
        }

        using var settings = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        using var parameters = app.NewParameterSet();
        parameters.AddReference("TargetSystem", settings);
        parameters.AddUInt16("WidthPixels", (ushort)width);
        parameters.AddUInt16("HeightPixels", (ushort)height);
        var output = session.Invoke(Ns, service, "GetVirtualSystemThumbnailImage", parameters);
        WaitForMethod(session, output, "get thumbnail");
        if (output["ImageData"] is not byte[] data || data.Length == 0)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure, "Hyper-V returned no image data for the thumbnail (the VM may have no screen to show).");
        }

        return new ThumbnailRaw(width, height, PixelsOf(data, width, height));
    });

    /// <summary>
    /// ImageData without its length prefix. Only an array exactly four bytes longer than the image whose first four bytes are
    /// its own length is changed; anything else is returned as it came, for the size check to judge.
    /// </summary>
    public static byte[] PixelsOf(byte[] data, int width, int height) =>
        data.LongLength == ((long)width * height * 2) + 4 && BinaryPrimitives.ReadUInt32BigEndian(data) == data.Length ? data[4..] : data;
}
