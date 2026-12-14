using System.Diagnostics;
using System.Text;

// A stand-in for `vhdkit-cli inspect [--max-bytes N] [--max-entries N] <path>`, for tests only. What it does comes from the file
// "<path>.stub": line 1 is the mode, the rest is the payload. The command line is checked first, so a test that passes the
// wrong shape of arguments sees a usage failure (exit 4) rather than a canned answer.
//
// Modes: json (print the payload, exit 0), exit:N (print the payload, exit N), hang, hangtree (hang, with a child that hangs
// too and whose pid is written to the file named in the payload), flood (write stdout until killed), two (print the payload
// twice, one per line), probe (write args, environment and working directory to the file named on payload line 1, then print
// payload line 2), leak (payload line 1 is a pid file, line 2 the answer: start a descendant that keeps stdout open, print, exit 0),
// slowleak (payload lines: pid file, sleep ms, answer: like leak, but the sleep is chosen), alloc (touch 400 MiB, print the payload), nonl (print the payload with no newline), crlf (print it with CRLF), utf8bad (print invalid UTF-8).
if (args is ["--child", var pidFile])
{
    // Written aside and renamed: a test that sees the file may read it at once and must never find it empty or half written.
    File.WriteAllText(pidFile + ".part", Environment.ProcessId.ToString());
    File.Move(pidFile + ".part", pidFile);
    Thread.Sleep(Timeout.Infinite);
}

// It also stands in for `isokit info <path>`, for the ISO inspector's tests.
if (args is not ["info", _]
    && (args.Length != 6 || args[0] != "inspect" || args[1] != "--max-bytes" || args[3] != "--max-entries"
        || !long.TryParse(args[2], out _) || !int.TryParse(args[4], out _)))
{
    Console.Out.Write("{\"ok\":false,\"error\":{\"kind\":\"usage\",\"message\":\"bad arguments\"}}\n");
    Console.Error.WriteLine("usage: " + string.Join(' ', args));
    return 4;
}

var path = args[^1];
var spec = File.ReadAllText(path + ".stub", Encoding.UTF8).Replace("\r\n", "\n");
var cut = spec.IndexOf('\n');
var mode = cut < 0 ? spec : spec[..cut];
var payload = cut < 0 ? "" : spec[(cut + 1)..].TrimEnd('\n');
var stdout = Console.OpenStandardOutput();

// A descendant that keeps standard output open, returned only once it is running (its pid file exists), however slow the machine.
void StartChildAndWait(string pidPath)
{
    Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--child", pidPath }, UseShellExecute = false, CreateNoWindow = true });
    while (!File.Exists(pidPath))
    {
        Thread.Sleep(10);
    }
}

void Write(string text)
{
    var bytes = new UTF8Encoding(false).GetBytes(text);
    stdout.Write(bytes, 0, bytes.Length);
    stdout.Flush();
}

switch (mode)
{
    case "json":
        Write(payload + "\n");
        return 0;
    case var m when m.StartsWith("exit:", StringComparison.Ordinal):
        Write(payload + "\n");
        return int.Parse(m[5..]);
    case "nonl":
        Write(payload);
        return 0;
    case "crlf":
        Write(payload + "\r\n");
        return 0;
    case "two":
        Write(payload + "\n" + payload + "\n");
        return 0;
    case "hex":
        stdout.Write(Convert.FromHexString(payload.Trim()));
        stdout.Flush();
        return 0;
    case "utf8bad":
        stdout.Write([0x7b, 0xff, 0xfe, 0x7d, 0x0a]);
        return 0;
    case "hang":
        Thread.Sleep(Timeout.Infinite);
        return 0;
    case "leak":
        // Prints a valid answer and exits at once, but leaves a descendant that inherited standard output (so the pipe stays open).
        var leakParts = payload.Split((char)10, 2);
        StartChildAndWait(leakParts[0]);
        Write(leakParts[1] + (char)10);
        return 0;
    case "slowleak":
    {
        // Payload lines: pid file, sleep in ms, answer. Starts a descendant that keeps stdout open, sleeps, prints the answer and exits 0.
        var slowParts = payload.Split((char)10, 3);
        StartChildAndWait(slowParts[0]);
        Thread.Sleep(int.Parse(slowParts[1]));
        Write(slowParts[2] + (char)10);
        return 0;
    }

    case "alloc":
    {
        // Commits and touches 400 MiB, then prints the payload. A job with a lower per-process memory limit kills it first.
        var block = new byte[400 * 1024 * 1024];
        for (var i = 0; i < block.Length; i += 4096)
        {
            block[i] = 1;
        }

        GC.KeepAlive(block);
        Write(payload + (char)10);
        return 0;
    }

    case "hangtree":
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--child", payload }, UseShellExecute = false, CreateNoWindow = true });
        Thread.Sleep(Timeout.Infinite);
        return 0;
    case "flood":
    {
        var chunk = new byte[65536];
        Array.Fill(chunk, (byte)'x');
        while (true)
        {
            stdout.Write(chunk, 0, chunk.Length);
        }
    }

    case "probe":
    {
        var lines = payload.Split('\n', 2);
        var env = Environment.GetEnvironmentVariables().Keys.Cast<string>().OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
        File.WriteAllText(
            lines[0],
            "args=" + string.Join('\u0001', args) + "\ncwd=" + Environment.CurrentDirectory + "\nenv=" + string.Join(',', env)
            + "\ncwdfiles=" + Directory.GetFileSystemEntries(Environment.CurrentDirectory).Length + "\nstdin=" + (Console.In.Read() == -1 ? "closed" : "open"));
        Write(lines[1] + "\n");
        return 0;
    }

    default:
        return 4;
}
