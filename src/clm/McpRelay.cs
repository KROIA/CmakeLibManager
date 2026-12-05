using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// `clm mcp`, what Claude Code starts: relays stdio to a worker (`clm mcp --worker`, the real server, <see cref="Mcp"/>) and
/// restarts the worker when the exe it runs from is replaced (the VS extension installs the new clm.exe after an update).
/// The swap waits until no request is open, replays the client's initialize handshake to the new worker and tells the
/// client that the tools changed, so Claude Code keeps its connection. Only this relay stays old until Claude Code restarts it.
/// </summary>
static class McpRelay
{
    const int PollMs = 3000;

    public static async Task<int> RunAsync(string projectDir)
    {
        var exe = Environment.ProcessPath!;
        var running = Stamp(exe);
        var gate = new SemaphoreSlim(1, 1);   // writing to the worker, and swapping it
        var open = new HashSet<string>();      // ids of client requests not answered yet
        string? initialize = null, initialized = null;
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var outputLock = new object();
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

        void Send(string line) { lock (outputLock) output.Write(line + "\n"); }

        Process Start() => Process.Start(new ProcessStartInfo(exe)
        {
            ArgumentList = { "mcp", "--worker", "--project", Path.GetFullPath(projectDir) },
            WorkingDirectory = Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,   // stderr stays ours: Claude Code logs it
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
        })!;

        var worker = Start();
        var exited = new TaskCompletionSource<int>();

        // Worker -> client. A worker that ends by itself (not swapped out) ends the relay.
        void Pump(Process p) => _ = Task.Run(async () =>
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                if (Response(line) is { } id) lock (open) open.Remove(id);
                Send(line);
            }
            if (p == worker) { p.WaitForExit(); exited.TrySetResult(p.ExitCode); }
        });
        Pump(worker);

        // Watches the exe: swaps when it changed and has stayed the same for one poll (a copy may still be running).
        _ = Task.Run(async () =>
        {
            string? last = running;
            while (true)
            {
                await Task.Delay(PollMs);
                var now = Stamp(exe);
                var stable = now == last;
                last = now;
                // Not in the middle of a handshake. Stateless clients (MCP 2026-07-28: server/discover, no initialize) need none.
                if (now == null || now == running || !stable || (initialize != null && initialized == null)) continue;
                await gate.WaitAsync();
                try
                {
                    lock (open) if (open.Count > 0) continue;   // try again on the next poll
                    var next = Start();
                    if (initialize != null && !await HandshakeAsync(next, initialize, initialized!))
                    {
                        try { next.Kill(); } catch (InvalidOperationException) { }
                        await Console.Error.WriteLineAsync("clm mcp: the new clm did not start; staying on the running one.");
                        running = now;   // don't retry the same broken file
                        continue;
                    }
                    var old = worker;
                    worker = next;
                    running = now;
                    Pump(next);
                    old.StandardInput.Close();
                    if (!old.WaitForExit(5000)) try { old.Kill(); } catch (InvalidOperationException) { }
                    Send("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""");
                    Send("""{"jsonrpc":"2.0","method":"notifications/prompts/list_changed"}""");
                }
                finally { gate.Release(); }
            }
        });

        // Client -> worker.
        var reading = Task.Run(async () =>
        {
            while (await input.ReadLineAsync() is { } line)
            {
                var (method, id) = Request(line);
                if (method == "initialize") initialize = line;
                if (method == "notifications/initialized") initialized = line;
                if (method != null && id != null) lock (open) open.Add(id);
                await gate.WaitAsync();
                try { await worker.StandardInput.WriteAsync(line + "\n"); await worker.StandardInput.FlushAsync(); }
                catch (IOException) { /* worker gone; its pump ends the relay */ }
                finally { gate.Release(); }
            }
        });

        if (await Task.WhenAny(reading, exited.Task) == exited.Task) return exited.Task.Result;
        // Client closed stdin: let the worker end the same way.
        worker.StandardInput.Close();
        if (!worker.WaitForExit(5000)) try { worker.Kill(); } catch (InvalidOperationException) { }
        return 0;
    }

    /// <summary>Sends the client's initialize to a new worker and swallows its answer; then the initialized notification.</summary>
    static async Task<bool> HandshakeAsync(Process p, string initialize, string initialized)
    {
        var id = Request(initialize).Id;
        try
        {
            await p.StandardInput.WriteAsync(initialize + "\n");
            await p.StandardInput.FlushAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (await p.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (Response(line) != id) continue;
                if (JsonNode.Parse(line)?["error"] != null) return false;
                await p.StandardInput.WriteAsync(initialized + "\n");
                await p.StandardInput.FlushAsync();
                return true;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Text.Json.JsonException) { }
        return false;
    }

    /// <summary>Method and id of a client message (id null for notifications and responses).</summary>
    static (string? Method, string? Id) Request(string line)
    {
        try
        {
            var m = JsonNode.Parse(line) as JsonObject;
            return (m?["method"]?.GetValue<string>(), m?["method"] != null ? m["id"]?.ToJsonString() : null);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return (null, null); }
    }

    /// <summary>The id of a response (a message with an id and no method), else null.</summary>
    static string? Response(string line)
    {
        try { return JsonNode.Parse(line) is JsonObject m && m["method"] == null ? m["id"]?.ToJsonString() : null; }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    static string? Stamp(string file)
    {
        var f = new FileInfo(file);
        return f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : null;
    }
}
