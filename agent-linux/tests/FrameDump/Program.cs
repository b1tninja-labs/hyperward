// Dumps reference frames as "name hex" lines using the repository's real Frame.Encode / AgentJson, for
// comparison with test_agent.py --dump-frames (see crosscheck.py). Protocol.cs is compiled in by FrameDump.csproj.
using HyperWard.Guest;

static void Dump(string name, byte[] frame) => Console.WriteLine($"{name} {Convert.ToHexString(frame).ToLowerInvariant()}");

var big = new byte[1280];
for (var i = 0; i < big.Length; i++)
{
    big[i] = (byte)(i % 256);
}

Dump("hello", Frame.EncodeJson(FrameType.Hello, 0, new HelloMessage("hyperward-agent-linux", 2, "Linux 6.6"), AgentJson.Default.HelloMessage));
Dump("start_v1", Frame.EncodeJson(FrameType.Start, 1, new StartMessage("cmd.exe", "/c echo hi", null, null), AgentJson.Default.StartMessage));
Dump("start_quoted", Frame.EncodeJson(FrameType.Start, 1, new StartMessage("cmd.exe", "/c \"echo hi\"", "C:\\x", null), AgentJson.Default.StartMessage));
Dump("start_pty", Frame.EncodeJson(FrameType.Start, 2, new StartMessage("sh", null, null, new PtySize(80, 24)), AgentJson.Default.StartMessage));
Dump("started", Frame.EncodeJson(FrameType.Started, 1, new StartedMessage(4242), AgentJson.Default.StartedMessage));
Dump("stdin", Frame.Encode(FrameType.Stdin, 1, "hello"u8));
Dump("stdin_close", Frame.Encode(FrameType.Stdin, 1, []));
Dump("stdout", Frame.Encode(FrameType.Stdout, 3, big));
Dump("stderr", Frame.Encode(FrameType.Stderr, 4, "err\n"u8));
Dump("exit", Frame.EncodeJson(FrameType.Exit, 1, new ExitMessage(137), AgentJson.Default.ExitMessage));
Dump("resize", Frame.EncodeJson(FrameType.Resize, 2, new PtySize(120, 40), AgentJson.Default.PtySize));
Dump("kill", Frame.Encode(FrameType.Kill, 7, []));
Dump("error", Frame.EncodeJson(FrameType.Error, 9, new ErrorMessage("Unexpected frame type 0x42."), AgentJson.Default.ErrorMessage));
Dump("max_channel", Frame.Encode(FrameType.Stdout, 0xFFFFFFFF, "x"u8));
Dump("max_payload", Frame.Encode(FrameType.Stdout, 5, Enumerable.Repeat((byte)0xAB, Frame.MaxPayload).ToArray()));
