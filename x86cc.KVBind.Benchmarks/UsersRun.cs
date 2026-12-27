using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using x86cc.KVBind.Sample.Api.DeepForms;

namespace x86cc.KVBind.Benchmarks;

/// <summary>
/// Many users editing large documents at once, against a running API process. Every user has a draft of their
/// own on one of <see cref="Documents"/> deep forms of about 10,000 values, and works as a person does: think
/// (half to one and a half times <c>thinkSeconds</c>), send one request, wait for the answer, repeat. 80% of the
/// requests patch three fields, 15% read the draft, 5% validate it; nobody commits. Because a user waits for the
/// answer, a server past its limit shows as growing response times and fewer requests than the users would send.
/// Records response times and the API's CPU and resident memory, and Postgres's when its container is named.
/// The client runs on the same machine, so its own CPU is reported too.
/// Set up once for the most users, then restart the API before each run, so its memory is that of the editing
/// alone and not of building the documents:
///   dotnet run -c Release --project x86cc.KVBind.Benchmarks -- users-setup &lt;apiUrl&gt; &lt;users&gt; [drafts.txt]
///   dotnet run -c Release --project x86cc.KVBind.Benchmarks -- users &lt;apiUrl&gt; &lt;apiPid|apiContainer&gt; &lt;users&gt; [drafts.txt] [seconds] [thinkSeconds] [report.md] [postgresContainer]
/// </summary>
public static class UsersRun
{
    private const int Documents = 20;
    private const int SetUpParallelism = 8;

    // The measuring stops here, so a run far past the limit cannot exhaust the machine.
    private const long MemoryLimit = 32L * 1024 * 1024 * 1024;

    private static readonly DeepFormShape Shape = DeepFormShape.OfSize(10_000);

    private static readonly string[] Leaves = DeepFormFiller.Slots(Shape).Where(slot => slot.IsLeaf).Select(slot => slot.Path).ToArray();

    public static async Task<int> SetUpAsync(string[] args)
    {
        using var http = Client(args[1]);
        var users = int.Parse(args[2], CultureInfo.InvariantCulture);
        var clock = Stopwatch.StartNew();
        await File.WriteAllLinesAsync(args.Length > 3 ? args[3] : "users-drafts.txt", await SetUpAsync(http, users));
        Console.WriteLine($"{Documents} documents of {Shape.FieldValues} values and {users} drafts in {clock.Elapsed.TotalSeconds:0} s");
        return 0;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var api = args[2];
        var users = int.Parse(args[3], CultureInfo.InvariantCulture);
        var drafts = (await File.ReadAllLinesAsync(args.Length > 4 ? args[4] : "users-drafts.txt")).Take(users).ToArray();
        var seconds = args.Length > 5 ? int.Parse(args[5], CultureInfo.InvariantCulture) : 30;
        var think = args.Length > 6 ? double.Parse(args[6], CultureInfo.InvariantCulture) : 10;
        var reportPath = args.Length > 7 ? args[7] : "users-report.md";
        var container = args.Length > 8 ? args[8] : null;
        if (drafts.Length < users)
        {
            throw new InvalidOperationException($"Only {drafts.Length} drafts were set up; run users-setup for {users} users first.");
        }

        using var http = Client(args[1]);

        // Everyone starts within one think time; measuring starts once all of them are working.
        var warmUp = TimeSpan.FromSeconds(think * 1.5);
        var results = new ConcurrentBag<Result>();
        var clock = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource();
        var working = drafts.Select((draft, user) => WorkAsync(http, draft, user, think, clock, results, stop.Token)).ToArray();

        await Task.Delay(warmUp);
        var measuredFrom = clock.Elapsed;
        var apiBefore = await UsageAsync(api);
        var clientCpu = Environment.CpuUsage.TotalTime;
        var postgresBefore = await UsageAsync(container);
        var memory = new List<long>();
        while (clock.Elapsed - measuredFrom < TimeSpan.FromSeconds(seconds) && memory.LastOrDefault() < MemoryLimit)
        {
            await Task.Delay(250);
            memory.Add((long)(await UsageAsync(api)).Memory);
        }

        var measuredTo = clock.Elapsed;
        var elapsed = (measuredTo - measuredFrom).TotalSeconds;
        var apiCores = ((await UsageAsync(api)).CpuSeconds - apiBefore.CpuSeconds) / elapsed;
        var clientCores = (Environment.CpuUsage.TotalTime - clientCpu).TotalSeconds / elapsed;
        var postgres = await UsageAsync(container);
        await stop.CancelAsync();
        await Task.WhenAll(working);

        // By completion, so answers that took longer than the run are not lost from the picture: requests still
        // waiting at the end are counted as such.
        var measured = results.Where(r => r.Finished >= measuredFrom && r.Finished <= measuredTo).ToList();
        var waiting = results.Count(r => r.Started <= measuredTo && r.Finished > measuredTo);
        var failed = measured.Where(r => r.Error is not null).ToList();
        var errors = string.Join(", ", failed.GroupBy(r => r.Error, StringComparer.Ordinal).Select(group => $"{group.Key}: {group.Count()}"));
        string Times(string kind)
        {
            var ms = measured.Where(r => r.Error is null && r.Kind == kind).Select(r => (r.Finished - r.Started).TotalMilliseconds).ToArray();
            return string.Create(CultureInfo.InvariantCulture, $"{LoadRun.Percentile(ms, 0.5):0} / {LoadRun.Percentile(ms, 0.95):0} / {LoadRun.Percentile(ms, 0.99):0}");
        }

        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"| {users} | {users / think:0.#} | {(measured.Count - failed.Count) / elapsed:0.#} | {Times("patch")} | {Times("get draft")} | {Times("validate")} | {apiCores:0.0} | {Mb(LoadRun.Percentile(memory.Select(m => (double)m), 0.5))} | {Mb(memory.Max())} | {(postgres.CpuSeconds - postgresBefore.CpuSeconds) / elapsed:0.0} | {Mb(postgres.Memory)} | {clientCores:0.0} | {waiting} | {failed.Count}{(failed.Count > 0 ? $" ({errors})" : string.Empty)} |");
        if (!File.Exists(reportPath))
        {
            await File.WriteAllTextAsync(reportPath, Header(think, seconds));
        }

        await File.AppendAllTextAsync(reportPath, line + Environment.NewLine);
        Console.WriteLine(line);
        return 0;
    }

    private static HttpClient Client(string baseUrl) =>
        new(new SocketsHttpHandler { MaxConnectionsPerServer = int.MaxValue }) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security Hotspot", "S2245:Using pseudorandom number generators (PRNGs) is security-sensitive", Justification = "A repeatable load, not a secret.")]
    private static async Task WorkAsync(HttpClient http, string draft, int user, double think, Stopwatch clock, ConcurrentBag<Result> results, CancellationToken stop)
    {
        var random = new Random(user);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(random.NextDouble() * think), stop);
            while (!stop.IsCancellationRequested)
            {
                results.Add(await RequestAsync(http, draft, random, clock));
                await Task.Delay(TimeSpan.FromSeconds((0.5 + random.NextDouble()) * think), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The run is over.
        }
    }

    private static async Task<Result> RequestAsync(HttpClient http, string draft, Random random, Stopwatch clock)
    {
        var kind = random.Next(100) switch { < 80 => "patch", < 95 => "get draft", _ => "validate" };
        var leaf = Leaves[random.Next(Leaves.Length)];
        var started = clock.Elapsed;
        string? error = null;
        try
        {
            using var response = kind switch
            {
                "patch" => await http.PostAsJsonAsync($"{draft}/patch", new[]
                {
                    new LoadRun.PatchRequest("SET", $"{leaf}/Detail/Price", random.Next(1, 500)),
                    new LoadRun.PatchRequest("SET", $"{leaf}/Notes", $"Edited {random.Next()}"),
                    new LoadRun.PatchRequest("SET", $"{leaf}/Quantity", random.Next(1, 9)),
                }),
                "get draft" => await http.GetAsync(draft),
                _ => await http.PostAsJsonAsync($"{draft}/validate", new { }),
            };
            await response.Content.CopyToAsync(Stream.Null);
            error = response.IsSuccessStatusCode ? null : ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
        {
            error = exception is TaskCanceledException ? "timeout" : exception.GetType().Name;
        }

        return new Result(kind, started, clock.Elapsed, error);
    }

    // The documents, filled and committed, then one draft per user, spread evenly over them.
    private static async Task<string[]> SetUpAsync(HttpClient http, int users)
    {
        var url = $"/api/models/{DeepFormModels.Name}";
        var build = DeepFormFiller.Build(Shape).Select(LoadRun.ToRequest).ToArray();
        var documents = new string[Documents];
        var drafts = new string[users];
        var options = new ParallelOptions { MaxDegreeOfParallelism = SetUpParallelism };

        await Parallel.ForAsync(0, Documents, options, async (i, _) =>
        {
            var created = await PostAsync(http, url, new { user = "setup", values = new Dictionary<string, string>(StringComparer.Ordinal) { ["Title"] = $"Users {i}" } });
            documents[i] = $"{url}/{created["id"]!.GetValue<string>()}";
            var draft = await PostAsync(http, $"{documents[i]}/drafts", new { user = "setup" });
            var draftUrl = $"{documents[i]}/drafts/{draft["draftId"]!.GetValue<string>()}";
            await PostAsync(http, $"{draftUrl}/patch", build);
            await PostAsync(http, $"{draftUrl}/commit", new { user = "setup" });
        });

        await Parallel.ForAsync(0, users, options, async (i, _) =>
        {
            var draft = await PostAsync(http, $"{documents[i % Documents]}/drafts", new { user = $"user-{i}" });
            drafts[i] = $"{documents[i % Documents]}/drafts/{draft["draftId"]!.GetValue<string>()}";
        });

        return drafts;
    }

    private static async Task<JsonObject> PostAsync<T>(HttpClient http, string url, T body)
    {
        using var response = await http.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        return response.IsSuccessStatusCode
            ? JsonNode.Parse(text) as JsonObject ?? []
            : throw new InvalidOperationException($"{url} answered {(int)response.StatusCode}: {text}");
    }

    // CPU seconds used so far and memory in use: of a process on this machine (by id) or of a container (by name,
    // from its cgroup). Zero when neither is named.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security Hotspot", "S4036:Searching OS commands in PATH is security-sensitive", Justification = "A developer tool that uses the developer's own docker.")]
    private static async Task<(double CpuSeconds, double Memory)> UsageAsync(string? source)
    {
        if (source is null)
        {
            return default;
        }

        if (int.TryParse(source, CultureInfo.InvariantCulture, out var pid))
        {
            using var process = Process.GetProcessById(pid);
            return (process.TotalProcessorTime.TotalSeconds, process.WorkingSet64);
        }

        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { "exec", source, "cat", "/sys/fs/cgroup/cpu.stat", "/sys/fs/cgroup/memory.current" })
        {
            start.ArgumentList.Add(argument);
        }

        using var docker = Process.Start(start)!;
        var lines = (await docker.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await docker.WaitForExitAsync();
        var usage = lines.First(line => line.StartsWith("usage_usec ", StringComparison.Ordinal))["usage_usec ".Length..];
        return (double.Parse(usage, CultureInfo.InvariantCulture) / 1_000_000, double.Parse(lines[^1], CultureInfo.InvariantCulture));
    }

    private static string Header(double think, int seconds) =>
        new StringBuilder()
            .AppendLine("# KVBind sample — many users editing 10,000-value documents")
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"{Documents} documents of {Shape.FieldValues} values, one draft per user, one request per user about every {think:0.#} s; {seconds} s measured per row, {Environment.ProcessorCount} cores shared by the API, Postgres and the client. Times are p50 / p95 / p99 in ms; CPU is in cores.")
            .AppendLine()
            .AppendLine("| users | wanted req/s | done req/s | patch 3 fields | get draft | validate | API CPU | API RAM p50 | API RAM max | Postgres CPU | Postgres RAM | client CPU | still waiting | failed |")
            .AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|")
            .ToString();

    private static string Mb(double bytes) => (bytes / 1048576d).ToString("0", CultureInfo.InvariantCulture) + " MB";

    private sealed record Result(string Kind, TimeSpan Started, TimeSpan Finished, string? Error);
}
