using System.IO.Pipes;
using System.Text.Json;

namespace Sockless.TaskManager.Features.Processes.Guests;

/// <param name="CpuTime">Nanoseconds the container has used, all its processors together.</param>
/// <param name="SystemTime">Nanoseconds every processor of the engine's machine has run; the CPU share is the ratio of the two deltas.</param>
/// <param name="Processors">Processors the engine's machine has: the VM's, which may be fewer than this computer's.</param>
/// <param name="Memory">In use less the file cache it can drop, as <c>docker stats</c> shows it.</param>
internal sealed record ContainerReading(
    string Id,
    string Name,
    string Image,
    ulong CpuTime,
    ulong SystemTime,
    int Processors,
    ulong? Memory);

/// <summary>What Docker's engine answered: its running containers, or why it couldn't be asked.</summary>
/// <param name="Containers">Null when no engine answers (Docker isn't running here).</param>
internal sealed record DockerReading(IReadOnlyList<ContainerReading>? Containers, string? Problem);

/// <summary>
/// Docker's engine API over its named pipe (Docker Desktop, either backend): running containers
/// and a one-shot stats reading of each. Read-only. Containers run inside the engine's VM, so
/// Windows sees their work only as the VM's vmmem process.
/// </summary>
internal sealed class DockerEngine : IDisposable
{
    /// <summary>The CLI's default pipe first; newer Docker Desktops also open the engine's own.</summary>
    private static readonly string[] Pipes = ["docker_engine", "dockerDesktopLinuxEngine"];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, HttpClient> _clients = [];
    private string? _pipe;

    public async Task<DockerReading> ReadAsync(CancellationToken cancel)
    {
        foreach (var pipe in _pipe is { } known ? [known] : Pipes)
        {
            try
            {
                var containers = await ListAsync(Client(pipe), cancel);
                _pipe = pipe;
                return new DockerReading(containers, null);
            }
            catch (Exception e) when (IsRefused(e))
            {
                return new DockerReading(null, "Docker's engine refused access: only members of the docker-users group can ask it.");
            }
            catch (Exception e) when (!cancel.IsCancellationRequested
                                      && e is HttpRequestException or IOException or TimeoutException
                                          or OperationCanceledException or JsonException or InvalidOperationException
                                          or KeyNotFoundException)
            {
            }
        }

        _pipe = null;
        return new DockerReading(null, null);
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
            client.Dispose();
        _clients.Clear();
    }

    private static bool IsRefused(Exception e) =>
        e is UnauthorizedAccessException || e.InnerException is UnauthorizedAccessException;

    private HttpClient Client(string pipe)
    {
        if (_clients.TryGetValue(pipe, out var client))
            return client;

        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancel) =>
            {
                var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await stream.ConnectAsync(ConnectTimeout, cancel);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            },
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
        };

        // The host name is never resolved: every connection is the pipe.
        client = new HttpClient(handler) { BaseAddress = new Uri("http://docker/"), Timeout = RequestTimeout };
        _clients[pipe] = client;
        return client;
    }

    private static async Task<IReadOnlyList<ContainerReading>> ListAsync(HttpClient client, CancellationToken cancel)
    {
        var running = new List<(string Id, string Name, string Image)>();
        using (var list = JsonDocument.Parse(await client.GetByteArrayAsync("containers/json", cancel)))
        {
            foreach (var container in list.RootElement.EnumerateArray())
            {
                var id = container.GetProperty("Id").GetString() ?? string.Empty;
                var name = container.TryGetProperty("Names", out var names) && names.GetArrayLength() > 0
                    ? names[0].GetString()?.TrimStart('/')
                    : null;
                var image = container.TryGetProperty("Image", out var i) ? i.GetString() : null;
                running.Add((id, name ?? id[..Math.Min(12, id.Length)], image ?? string.Empty));
            }
        }

        var stats = await Task.WhenAll(running.Select(c => StatsAsync(client, c.Id, c.Name, c.Image, cancel)));
        return [.. stats.OfType<ContainerReading>()];
    }

    /// <summary>One container's counters, or null if it stopped in between.</summary>
    private static async Task<ContainerReading?> StatsAsync(HttpClient client, string id, string name, string image, CancellationToken cancel)
    {
        byte[] body;
        try
        {
            // one-shot: answer at once, without waiting a second to fill in the previous reading.
            body = await client.GetByteArrayAsync($"containers/{id}/stats?stream=false&one-shot=true", cancel);
        }
        catch (HttpRequestException)
        {
            return null;
        }

        using var stats = JsonDocument.Parse(body);
        var root = stats.RootElement;
        ulong cpu = 0, system = 0;
        var processors = 0;
        if (root.TryGetProperty("cpu_stats", out var cpuStats))
        {
            if (cpuStats.TryGetProperty("cpu_usage", out var usage) && usage.TryGetProperty("total_usage", out var total))
                total.TryGetUInt64(out cpu);
            if (cpuStats.TryGetProperty("system_cpu_usage", out var systemUsage))
                systemUsage.TryGetUInt64(out system);
            if (cpuStats.TryGetProperty("online_cpus", out var online))
                online.TryGetInt32(out processors);
        }

        ulong? memory = null;
        if (root.TryGetProperty("memory_stats", out var memoryStats)
            && memoryStats.TryGetProperty("usage", out var used) && used.TryGetUInt64(out var bytes))
        {
            // cgroup v2 names the dropable cache inactive_file, v1 total_inactive_file.
            ulong cache = 0;
            if (memoryStats.TryGetProperty("stats", out var detail)
                && (detail.TryGetProperty("inactive_file", out var inactive) || detail.TryGetProperty("total_inactive_file", out inactive)))
                inactive.TryGetUInt64(out cache);
            memory = bytes > cache ? bytes - cache : bytes;
        }

        return new ContainerReading(id, name, image, cpu, system, processors, memory);
    }
}
