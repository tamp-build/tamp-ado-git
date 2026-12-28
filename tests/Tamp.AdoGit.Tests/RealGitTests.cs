using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Tamp.AdoGit.Tests;

/// <summary>Runs the git on PATH against a remote in this process. Nothing leaves the machine, and the PAT is made up.</summary>
public sealed class RealGitTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(180);
    private const string Commit = "1111111111111111111111111111111111111111";

    [Fact]
    public async Task Git_Sends_The_Header_It_Reads_From_The_Environment()
    {
        const string raw = "made-up-pat";
        using var remote = new RemoteThatWantsAuthorization();

        var plan = AdoGit.LsRemote(new Tool(FindGit()), new Secret("ado-pat", raw), s => s
            .SetRemote(remote.Url)
            .SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1")
            .SetEnvironmentVariable("GIT_CONFIG_GLOBAL", OperatingSystem.IsWindows() ? "NUL" : "/dev/null")
            .SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0")
            .SetEnvironmentVariable("NO_PROXY", "127.0.0.1"));

        var clock = Stopwatch.StartNew();
        var result = await Task.Run(() => ProcessRunner.Capture(plan)).WaitAsync(HangGuard);

        var output = string.Join('\n', result.Lines.Select(l => $"{l.Type}: {l.Text}"));
        var report = $"exit {result.ExitCode} after {clock.Elapsed}\n{output}\nAuthorization headers: {string.Join(" | ", remote.Received)}";
        Assert.True(result.ExitCode == 0, report);
        Assert.True(output.Contains($"{Commit}\trefs/heads/main"), report);
        Assert.True(remote.Received.Count > 0, report);
        Assert.All(remote.Received, h => Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + raw)), h));
    }

    private static AbsolutePath FindGit()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(d => d.Length > 0)
            .Select(d => Path.Combine(d.Trim('"'), name))
            .FirstOrDefault(File.Exists);
        Assert.True(path is not null, "git is not on PATH");
        return AbsolutePath.Create(path!);
    }

    /// <summary>The first answer of a git server with one branch, and 401 for a request without an Authorization header.</summary>
    private sealed class RemoteThatWantsAuthorization : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public RemoteThatWantsAuthorization()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/repo.git";
            _ = ServeAsync();
        }

        public string Url { get; }
        public List<string> Received { get; } = [];

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await AnswerAsync(client.GetStream());
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Disposed: the test is over.
            }
        }

        private async Task AnswerAsync(NetworkStream stream)
        {
            const string name = "Authorization:";
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? authorization = null;
            while (await reader.ReadLineAsync() is { Length: > 0 } line)
            {
                if (line.StartsWith(name, StringComparison.OrdinalIgnoreCase)) authorization = line[name.Length..].Trim();
            }

            var answer = "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            if (authorization is not null)
            {
                lock (Received) Received.Add(authorization);
                var body = Packet("# service=git-upload-pack\n") + "0000" + Packet($"{Commit} refs/heads/main\0agent=test\n") + "0000";
                answer = $"HTTP/1.1 200 OK\r\nContent-Type: application/x-git-upload-pack-advertisement\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
        }

        // A git packet: four hex digits for the length, themselves included, and the text.
        private static string Packet(string text) => $"{text.Length + 4:x4}{text}";

        public void Dispose() => _listener.Dispose();
    }
}
