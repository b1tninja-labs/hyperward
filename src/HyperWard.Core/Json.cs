using System.Text.Json.Serialization;

namespace HyperWard.Core;

/// <summary>
/// Source-generated JSON metadata, so serialization works under NativeAOT and trimming.
/// The JSON shape is internal to the C ABI; the C# records are the real contract.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(VmInfo))]
[JsonSerializable(typeof(List<VmInfo>))]
[JsonSerializable(typeof(IReadOnlyList<VmInfo>))]
[JsonSerializable(typeof(CheckpointInfo))]
[JsonSerializable(typeof(IReadOnlyList<CheckpointInfo>))]
[JsonSerializable(typeof(CreateVmRequest))]
[JsonSerializable(typeof(VmSettings))]
[JsonSerializable(typeof(VmPatch))]
[JsonSerializable(typeof(HostSettings))]
[JsonSerializable(typeof(HostPatch))]
[JsonSerializable(typeof(ExportRequest))]
[JsonSerializable(typeof(ExportInfo))]
[JsonSerializable(typeof(ImportRequest))]
[JsonSerializable(typeof(CreateVhdRequest))]
[JsonSerializable(typeof(AttachDiskRequest))]
[JsonSerializable(typeof(DiskInfo))]
[JsonSerializable(typeof(IReadOnlyList<DiskInfo>))]
[JsonSerializable(typeof(AddDvdDriveRequest))]
[JsonSerializable(typeof(InsertIsoRequest))]
[JsonSerializable(typeof(DvdDriveInfo))]
[JsonSerializable(typeof(IReadOnlyList<DvdDriveInfo>))]
[JsonSerializable(typeof(CreateSwitchRequest))]
[JsonSerializable(typeof(SwitchInfo))]
[JsonSerializable(typeof(IReadOnlyList<SwitchInfo>))]
[JsonSerializable(typeof(AddNicRequest))]
[JsonSerializable(typeof(NicInfo))]
[JsonSerializable(typeof(PortFeatures))]
[JsonSerializable(typeof(IReadOnlyList<NicInfo>))]
[JsonSerializable(typeof(ThumbnailInfo))]
[JsonSerializable(typeof(GuestInfo))]
[JsonSerializable(typeof(GuestCopyRequest))]
[JsonSerializable(typeof(GuestCopyInfo))]
[JsonSerializable(typeof(ScreenSize))]
public sealed partial class HyperWardJsonContext : JsonSerializerContext;
