using System.Security;
using HyperWard.Core;

namespace HyperWard.Wmi;

/// <summary>
/// Differencing disks. Passed on a host (2026-12-12). Microsoft's CreateVirtualHardDisk page takes one parameter, VirtualDiskSettingData,
/// an embedded Msvm_VirtualHardDiskSettingData; that class's page gives Type 4 as Differencing, Format 3 as VHDX, and
/// <c>ParentPath</c> as a read/write string ("the parent of the virtual hard disk"). No page says that MaxInternalSize must be
/// left out for a differencing disk, so it is left out because the size is the parent's, and the host will say if it disagrees.
/// Nothing on any page of the Msvm_ResourceAllocationSettingData or Msvm_StorageAllocationSettingData classes says how a
/// disk is attached read-only: <c>Access</c> is listed as read-only and no method page sets it, so read-only attach stays
/// <c>NOT_IMPLEMENTED</c> (see docs/research/wmi-disks-and-adapters.md).
/// </summary>
public sealed partial class WmiBackend
{
    /// <summary>The Msvm_VirtualHardDiskSettingData.Type of a differencing disk.</summary>
    public const int VhdTypeDifferencing = 4;

    /// <summary>
    /// The embedded Msvm_VirtualHardDiskSettingData for a differencing disk, as CIM-XML written by hand (as for the other kinds).
    /// Public only so that its form can be tested without Hyper-V.
    /// </summary>
    public static string DifferencingXml(string path, string parentPath) =>
        "<INSTANCE CLASSNAME=\"Msvm_VirtualHardDiskSettingData\">"
        + $"<PROPERTY NAME=\"Type\" TYPE=\"uint16\"><VALUE>{VhdTypeDifferencing}</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"Format\" TYPE=\"uint16\"><VALUE>3</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"Path\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(path)}</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"ParentPath\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(parentPath)}</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"BlockSize\" TYPE=\"uint32\"><VALUE>33554432</VALUE></PROPERTY>"
        + "</INSTANCE>";

    private static string DiskSettingXml(CreateVhdRequest request)
    {
        if (request.Kind == "differencing")
        {
            return DifferencingXml(
                request.Path,
                request.ParentPath ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A differencing disk needs a parent path."));
        }

        var type = request.Kind == "fixed" ? 2 : 3;
        var bytes = checked(request.SizeGb * 1024L * 1024 * 1024);
        return "<INSTANCE CLASSNAME=\"Msvm_VirtualHardDiskSettingData\">"
            + $"<PROPERTY NAME=\"Type\" TYPE=\"uint16\"><VALUE>{type}</VALUE></PROPERTY>"
            + "<PROPERTY NAME=\"Format\" TYPE=\"uint16\"><VALUE>3</VALUE></PROPERTY>"
            + $"<PROPERTY NAME=\"Path\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(request.Path)}</VALUE></PROPERTY>"
            + $"<PROPERTY NAME=\"MaxInternalSize\" TYPE=\"uint64\"><VALUE>{bytes}</VALUE></PROPERTY>"
            + "</INSTANCE>";
    }
}
