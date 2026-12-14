using System.Diagnostics;
using System.Runtime.CompilerServices;
using NativeCim;

// Phase 0 spike: Hyper-V WMI method calls with embedded-instance arguments, through Mi.dll.
// Creates ONE throwaway VM named nativecim-spike-*, changes its memory, then destroys it.
// Touches nothing else. Needs elevation or Hyper-V Administrators membership.
const string Ns = "root/virtualization/v2";
const uint JobStarted = 4096;

Console.WriteLine($"NativeAOT: {!RuntimeFeature.IsDynamicCodeSupported}");
var name = "nativecim-spike-" + Guid.NewGuid().ToString("N")[..8];

using var app = MiApplication.Initialize("nativecim/hyperv-spike/0.0.1");
using var session = app.NewLocalSession();

var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
if (services.Count == 0)
{
    // Without Hyper-V rights the provider hides the service instead of returning access denied.
    Console.WriteLine("Msvm_VirtualSystemManagementService is not visible. Run elevated or as a Hyper-V Administrators member.");
    return 2;
}

using var service = services[0];
var exitCode = 1;
try
{
    // 1. DefineSystem. SystemSettings is an EmbeddedInstance string: build the instance, then CIM-XML it.
    using (var vssd = app.NewInstance("Msvm_VirtualSystemSettingData"))
    using (var parameters = app.NewParameterSet())
    {
        vssd.AddString("ElementName", name);
        vssd.AddString("VirtualSystemSubType", "Microsoft:Hyper-V:SubType:2");
        var xml = vssd.ToCimXml(app);
        Console.WriteLine($"SystemSettings CIM-XML: {xml[..Math.Min(100, xml.Length)]}...");
        parameters.AddString("SystemSettings", xml);

        var output = Time("DefineSystem", () => session.Invoke(Ns, service, "DefineSystem", parameters));
        WaitForJob(output, "DefineSystem");
        var resulting = output["ResultingSystem"] as CimInstance;
        Console.WriteLine($"  ResultingSystem: {resulting?["ElementName"]} {resulting?["Name"]}");
    }

    var vm = session.QueryInstances(Ns, $"SELECT Name, ElementName FROM Msvm_ComputerSystem WHERE ElementName='{name}'").Single();
    var vmId = (string)vm["Name"]!;
    Console.WriteLine($"created: {vm["ElementName"]} {vmId}");

    // 2. ModifyResourceSettings. ResourceSettings is an EmbeddedInstance string array.
    using (var memory = OwnedMemorySettings(vmId))
    using (var parameters = app.NewParameterSet())
    {
        Console.WriteLine($"memory before: {memory.Snapshot()["VirtualQuantity"]} MB");
        memory.SetUInt64("VirtualQuantity", 2048);
        parameters.AddStringArray("ResourceSettings", [memory.ToCimXml(app)]);
        var output = Time("ModifyResourceSettings", () => session.Invoke(Ns, service, "ModifyResourceSettings", parameters));
        WaitForJob(output, "ModifyResourceSettings");
    }

    using (var memory = OwnedMemorySettings(vmId))
    {
        var after = memory.Snapshot()["VirtualQuantity"];
        Console.WriteLine($"memory after: {after} MB");
        exitCode = after is ulong mb && mb == 2048 ? 0 : 1;
    }
}
catch (MiException ex)
{
    Console.WriteLine($"ERROR: {ex.Message}");
}
finally
{
    // 3. DestroySystem. AffectedSystem is a reference to the VM.
    foreach (var vm in session.QueryOwned(Ns, $"SELECT * FROM Msvm_ComputerSystem WHERE ElementName='{name}'"))
    {
        using (vm)
        using (var parameters = app.NewParameterSet())
        {
            parameters.AddReference("AffectedSystem", vm);
            var output = Time("DestroySystem", () => session.Invoke(Ns, service, "DestroySystem", parameters));
            WaitForJob(output, "DestroySystem");
        }
    }

    var left = session.QueryInstances(Ns, "SELECT Name FROM Msvm_ComputerSystem WHERE ElementName LIKE 'nativecim-spike-%'");
    Console.WriteLine($"spike VMs left: {left.Count}");
    if (left.Count != 0)
    {
        exitCode = 1;
    }
}

return exitCode;

MiInstance OwnedMemorySettings(string vmId)
{
    // The realized settings' InstanceIDs start with "Microsoft:<VM GUID>".
    MiInstance? match = null;
    foreach (var m in session.QueryOwned(Ns, "SELECT * FROM Msvm_MemorySettingData"))
    {
        var id = m.Snapshot()["InstanceID"] as string;
        if (match is null && id is not null && id.StartsWith($"Microsoft:{vmId}", StringComparison.OrdinalIgnoreCase))
        {
            match = m;
        }
        else
        {
            m.Dispose();
        }
    }

    return match ?? throw new MiException(NativeCim.Interop.MiResult.NotFound, $"no Msvm_MemorySettingData for {vmId}");
}

void WaitForJob(CimInstance output, string what)
{
    var returnValue = Convert.ToUInt32(output["ReturnValue"]);
    Console.WriteLine($"  {what} ReturnValue={returnValue}");
    if (returnValue == 0)
    {
        return;
    }

    if (returnValue != JobStarted || output["Job"] is not CimInstance jobRef)
    {
        throw new MiException(NativeCim.Interop.MiResult.Failed, $"{what} returned {returnValue}");
    }

    var jobId = ((string)jobRef["InstanceID"]!).Replace("'", "''");
    var sw = Stopwatch.StartNew();
    while (true)
    {
        var job = session.QueryInstances(Ns, $"SELECT JobState, ErrorCode, ErrorDescription FROM Msvm_ConcreteJob WHERE InstanceID='{jobId}'").Single();
        var state = Convert.ToUInt16(job["JobState"]);
        if (state is not (3 or 4)) // 3 Starting, 4 Running
        {
            Console.WriteLine($"  {what} job JobState={state} ErrorCode={job["ErrorCode"]} {job["ErrorDescription"]} after {sw.ElapsedMilliseconds} ms");
            if (state != 7) // 7 Completed
            {
                throw new MiException(NativeCim.Interop.MiResult.Failed, $"{what} job ended in state {state}");
            }

            return;
        }

        Thread.Sleep(100);
    }
}

static T Time<T>(string what, Func<T> call)
{
    var sw = Stopwatch.StartNew();
    var result = call();
    Console.WriteLine($"  {what} call took {sw.ElapsedMilliseconds} ms");
    return result;
}
