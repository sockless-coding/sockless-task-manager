namespace Sockless.TaskManager.Core.Interop;

/// <summary>
/// Puts a Hyper-V virtual machine's processor time on its <c>vmmem</c> process (WSL 2 and Docker
/// Desktop as <c>vmmemWSL</c>, Windows Sandbox and Hyper-V VMs as <c>vmmem</c>). A VM's virtual
/// processors run in the hypervisor, not in host threads, so <c>SystemProcessInformation</c> books
/// their time to the idle process and the VM looks idle while the CPU graph is pinned.
/// </summary>
/// <remarks>
/// Both sources are cumulative 100 ns counts since the VM started, like <see cref="SystemProcess.CpuTime"/>,
/// so callers keep taking deltas. With one VM, the hypervisor's own counters (about half a millisecond)
/// are all its time. With several, they can't be told apart without elevation (their worker processes
/// can't be read), so the Process counter set, which credits each one (about 5 ms), is read instead.
/// Nothing is queried while no VM is running. Shared by Processes and Users; safe from any thread.
/// </remarks>
internal static class VirtualMachineTime
{
    private const string VirtualProcessors = @"\Hyper-V Hypervisor Virtual Processor(*)\% Total Run Time";
    private const string VmProcessTime = @"\Process(vmmem*)\% Processor Time";
    private const string VmProcessId = @"\Process(vmmem*)\ID Process";

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, long> Times = [];
    private static readonly Dictionary<string, long> Ids = [];
    private static Source? _processors;
    private static Source? _processes;
    private static bool _processorsOpened;
    private static bool _processesOpened;

    /// <summary>Adds VM time to the <c>vmmem</c> entries of <paramref name="processes"/>, in place.</summary>
    public static void Add(List<SystemProcess> processes)
    {
        int first = -1, count = 0;
        for (var i = 0; i < processes.Count; i++)
        {
            if (processes[i].Name.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase))
            {
                first = first < 0 ? i : first;
                count++;
            }
        }

        if (count == 0)
            return;

        lock (Gate)
        {
            if (count == 1)
                AddAllProcessors(processes, first);
            else
                AddPerProcess(processes);
        }
    }

    private static void AddAllProcessors(List<SystemProcess> processes, int index)
    {
        if (!_processorsOpened)
        {
            _processorsOpened = true;
            _processors = Source.Open(VirtualProcessors);
        }

        if (_processors?.Read(0, Times) != true)
            return;

        long total = 0;
        foreach (var (name, ticks) in Times)
        {
            if (name != "_Total")
                total += ticks;
        }

        var vm = processes[index];
        processes[index] = vm with { CpuTime = vm.CpuTime + total };
    }

    private static void AddPerProcess(List<SystemProcess> processes)
    {
        if (!_processesOpened)
        {
            _processesOpened = true;
            _processes = Source.Open(VmProcessTime, VmProcessId);
        }

        if (_processes?.Read(0, Times) != true || !_processes.Read(1, Ids))
            return;

        var byId = new Dictionary<int, long>(Ids.Count);
        foreach (var (instance, id) in Ids)
        {
            if (Times.TryGetValue(instance, out var ticks))
                byId[(int)id] = ticks;
        }

        for (var i = 0; i < processes.Count; i++)
        {
            var p = processes[i];
            if (byId.TryGetValue(p.Id, out var ticks) && ticks > p.CpuTime)
                processes[i] = p with { CpuTime = ticks };
        }
    }

    /// <summary>A query, opened once: null where the counters don't exist (no hypervisor).</summary>
    private sealed class Source(PdhQuery query, PdhCounter[] counters)
    {
        private bool _failed;

        public static Source? Open(params string[] paths)
        {
            var query = new PdhQuery();
            var counters = new PdhCounter[paths.Length];
            for (var i = 0; i < paths.Length; i++)
            {
                if (query.TryAdd(paths[i]) is not { } counter)
                {
                    query.Dispose();
                    return null;
                }

                counters[i] = counter;
            }

            return new Source(query, counters);
        }

        /// <summary>Collects (for the first counter) and reads one counter's raw values.</summary>
        public bool Read(int counter, Dictionary<string, long> into)
        {
            if (counter == 0)
                _failed = !query.Collect();

            if (_failed)
                return false;

            counters[counter].ReadRawInstances(into);
            return into.Count > 0;
        }
    }
}
