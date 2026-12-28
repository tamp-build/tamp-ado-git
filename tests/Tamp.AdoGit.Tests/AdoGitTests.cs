using System;
using System.Linq;
using System.Text;
using Tamp;
using Tamp.AdoGit;
using Xunit;

namespace Tamp.AdoGit.Tests;

public sealed class AdoGitTests
{
    private const string AuthOption = "--config-env=http.extraHeader=TAMP_ADOGIT_AUTH_HEADER";

    private static Tool FakeTool() => new(AbsolutePath.Create("/fake/git"));
    private static Secret FakePat() => new("ado-pat", "abc123");

    private static int IndexOf(IReadOnlyList<string> args, string token)
    {
        for (var i = 0; i < args.Count; i++) if (args[i] == token) return i;
        return -1;
    }

    // ---- Auth header construction ----

    [Fact]
    public void BuildAuthHeader_Matches_Basic_Format()
    {
        var pat = new Secret("p", "supersecret");
        var header = AdoGit.BuildAuthHeader(pat);
        var expected = "AUTHORIZATION: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":supersecret"));
        Assert.Equal(expected, header);
    }

    [Fact]
    public void Plan_Tells_Git_To_Read_The_Header_From_The_Environment()
    {
        var plan = AdoGit.Fetch(FakeTool(), FakePat());
        Assert.Equal(AuthOption, plan.Arguments[0]);
        Assert.Equal("fetch", plan.Arguments[1]);
        Assert.Equal("AUTHORIZATION: Basic OmFiYzEyMw==", plan.Environment["TAMP_ADOGIT_AUTH_HEADER"]); // :abc123
    }

    // tamp-ado-git#20: base64 is reversible, so neither form may be on the command line.
    [Fact]
    public void Neither_Pat_Nor_Its_Base64_Is_In_An_Argument_Of_Any_Verb()
    {
        const string raw = "hunter2-made-up";
        var pat = new Secret("ado-pat", raw);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + raw));
        var plans = new[]
        {
            AdoGit.Fetch(FakeTool(), pat, s => s.SetRefspec("main").SetTags().SetPrune().SetDepth(1).AddConfig("user.name", "CI Bot")),
            AdoGit.Push(FakeTool(), pat, s => s.SetRef("main").SetForceWithLease().SetTags().SetUpstreamFlag().SetDryRun()),
            AdoGit.PullRebase(FakeTool(), pat, s => s.SetBranch("main")),
            AdoGit.Clone(FakeTool(), pat, s => s.SetUrl("https://dev.azure.com/o/p/_git/r").SetBranch("main").SetDepth(1).SetTargetDirectory("r")),
            AdoGit.LsRemote(FakeTool(), pat, s => s.SetHeadsOnly().SetTagsOnly().SetExitCode().SetRef("main")),
            AdoGit.Raw(FakeTool(), pat, "submodule", "update"),
        };

        Assert.All(plans, plan =>
        {
            Assert.Equal(AuthOption, plan.Arguments[0]);
            Assert.All(plan.Arguments, a =>
            {
                Assert.DoesNotContain(raw, a);
                Assert.DoesNotContain(b64, a);
            });
            Assert.Equal("AUTHORIZATION: Basic " + b64, plan.Environment["TAMP_ADOGIT_AUTH_HEADER"]);
            Assert.Equal([raw, b64], plan.Secrets.Select(s => s.Reveal()));
        });
    }

    [Theory]
    [InlineData("TAMP_ADOGIT_AUTH_HEADER")]
    [InlineData("Tamp_AdoGit_Auth_Header")]
    public void Reserved_Variable_Of_The_Caller_Throws(string name)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            AdoGit.Fetch(FakeTool(), FakePat(), s => s.SetEnvironmentVariable(name, "x")));
        Assert.Contains("TAMP_ADOGIT_AUTH_HEADER is reserved", ex.Message);
    }

    [Fact]
    public void Callers_Environment_Is_Kept_And_Not_Changed()
    {
        var settings = new AdoGitFetchSettings();
        settings.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");

        // Twice: a settings object can be used again.
        AdoGit.Fetch(FakeTool(), FakePat(), settings);
        var plan = AdoGit.Fetch(FakeTool(), FakePat(), settings);

        Assert.Equal("0", plan.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal(["GIT_TERMINAL_PROMPT"], settings.EnvironmentVariables.Keys);
    }

    [Fact]
    public void Plan_Registers_Pat_In_Secrets_List()
    {
        var pat = FakePat();
        var plan = AdoGit.Fetch(FakeTool(), pat);
        Assert.Contains(pat, plan.Secrets);
    }

    // tamp-ado-git#5: the base64 credential actually transmitted in the auth header is a different
    // literal than the raw PAT; it must be registered as a derived Secret so redaction covers it.
    [Fact]
    public void Plan_Registers_Derived_Base64_Credential_So_Redaction_Covers_The_Header()
    {
        var pat = new Secret("ado-pat", "hunter2");
        var plan = AdoGit.Fetch(FakeTool(), pat);

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(":hunter2"));

        // Two secrets registered: the raw PAT and its derived base64 credential.
        Assert.Equal(2, plan.Secrets.Count);
        Assert.Contains(pat, plan.Secrets);
        Assert.Contains(plan.Secrets, s => s.Reveal() == b64);

        // And the plan printed the way the executor prints a dry run, with its env: line, shows neither.
        var table = new RedactionTable();
        table.RegisterAll(plan);
        var printed = new StringWriter();
        using (var redacted = new RedactingTextWriter(printed, table))
            ProcessRunner.Print(plan, "Fetch", null, redacted);
        Assert.Contains("TAMP_ADOGIT_AUTH_HEADER=AUTHORIZATION: Basic ", printed.ToString());
        Assert.DoesNotContain(b64, printed.ToString());        // the encoded credential is gone
        Assert.DoesNotContain("hunter2", printed.ToString());  // and so is the raw PAT
    }

    [Fact]
    public void Plan_Rejects_Null_Tool()
    {
        Assert.Throws<ArgumentNullException>(() => AdoGit.Fetch(null!, FakePat()));
    }

    [Fact]
    public void Plan_Rejects_Null_Pat()
    {
        Assert.Throws<ArgumentNullException>(() => AdoGit.Fetch(FakeTool(), null!));
    }

    // ---- Fetch ----

    [Fact]
    public void Fetch_Defaults_Remote_To_Origin()
    {
        var plan = AdoGit.Fetch(FakeTool(), FakePat());
        Assert.Contains("fetch", plan.Arguments);
        Assert.Contains("origin", plan.Arguments);
    }

    [Fact]
    public void Fetch_Tags_Prune_Depth_Refspec()
    {
        var plan = AdoGit.Fetch(FakeTool(), FakePat(), s => s
            .SetRemote("upstream")
            .SetRefspec("refs/heads/main")
            .SetTags()
            .SetPrune()
            .SetDepth(50));
        Assert.Contains("--tags", plan.Arguments);
        Assert.Contains("--prune", plan.Arguments);
        Assert.Contains("--depth=50", plan.Arguments);
        Assert.Contains("upstream", plan.Arguments);
        Assert.Contains("refs/heads/main", plan.Arguments);
    }

    // ---- Push ----

    [Fact]
    public void Push_Requires_Ref()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AdoGit.Push(FakeTool(), FakePat(), _ => { }).Arguments.ToList());
    }

    [Fact]
    public void Push_Default_Shape()
    {
        var plan = AdoGit.Push(FakeTool(), FakePat(), s => s.SetRef("HEAD:refs/heads/main"));
        Assert.Contains("push", plan.Arguments);
        Assert.Contains("origin", plan.Arguments);
        Assert.Contains("HEAD:refs/heads/main", plan.Arguments);
    }

    [Fact]
    public void Push_ForceWithLease_Tags_Upstream_DryRun()
    {
        var plan = AdoGit.Push(FakeTool(), FakePat(), s => s
            .SetRef("feature")
            .SetForceWithLease()
            .SetTags()
            .SetUpstreamFlag()
            .SetDryRun());
        Assert.Contains("--force-with-lease", plan.Arguments);
        Assert.Contains("--tags", plan.Arguments);
        Assert.Contains("-u", plan.Arguments);
        Assert.Contains("--dry-run", plan.Arguments);
    }

    // ---- PullRebase ----

    [Fact]
    public void PullRebase_Adds_Autostash_By_Default()
    {
        var plan = AdoGit.PullRebase(FakeTool(), FakePat());
        Assert.Contains("pull", plan.Arguments);
        Assert.Contains("--rebase", plan.Arguments);
        Assert.Contains("--autostash", plan.Arguments);
    }

    [Fact]
    public void PullRebase_With_Branch()
    {
        var plan = AdoGit.PullRebase(FakeTool(), FakePat(), s => s.SetBranch("main"));
        Assert.Contains("origin", plan.Arguments);
        Assert.Contains("main", plan.Arguments);
    }

    // ---- Clone ----

    [Fact]
    public void Clone_Requires_Url()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AdoGit.Clone(FakeTool(), FakePat(), _ => { }).Arguments.ToList());
    }

    [Fact]
    public void Clone_With_Url_Branch_Depth_Target()
    {
        var plan = AdoGit.Clone(FakeTool(), FakePat(), s => s
            .SetUrl("https://dev.azure.com/org/proj/_git/repo")
            .SetTargetDirectory("./repo")
            .SetBranch("main")
            .SetDepth(1));
        Assert.Contains("clone", plan.Arguments);
        Assert.Contains("--depth=1", plan.Arguments);
        Assert.Equal("main", plan.Arguments[IndexOf(plan.Arguments, "--branch") + 1]);
        Assert.Contains("https://dev.azure.com/org/proj/_git/repo", plan.Arguments);
        Assert.Contains("./repo", plan.Arguments);
    }

    // ---- LsRemote ----

    [Fact]
    public void LsRemote_HeadsOnly_ExitCode()
    {
        var plan = AdoGit.LsRemote(FakeTool(), FakePat(), s => s
            .SetHeadsOnly().SetExitCode().SetRef("refs/heads/release-v2"));
        Assert.Contains("ls-remote", plan.Arguments);
        Assert.Contains("--heads", plan.Arguments);
        Assert.Contains("--exit-code", plan.Arguments);
        Assert.Contains("refs/heads/release-v2", plan.Arguments);
    }

    // ---- Extra config ----

    [Fact]
    public void AddConfig_Threads_Through_As_Dash_C_Pair()
    {
        var plan = AdoGit.Fetch(FakeTool(), FakePat(), s => s
            .AddConfig("user.email", "ci@example.com")
            .AddConfig("user.name", "CI Bot"));
        // The auth header option is first, then the two pairs we added.
        Assert.Equal(AuthOption, plan.Arguments[0]);
        var dashCIndices = Enumerable.Range(0, plan.Arguments.Count)
            .Where(i => plan.Arguments[i] == "-c").ToList();
        Assert.Equal([1, 3], dashCIndices);
        Assert.Contains("user.email=ci@example.com", plan.Arguments);
        Assert.Contains("user.name=CI Bot", plan.Arguments);
    }

    // ---- Raw ----

    [Fact]
    public void Raw_Allows_Arbitrary_Git_Verb()
    {
        var plan = AdoGit.Raw(FakeTool(), FakePat(), "rev-parse", "HEAD");
        Assert.Contains("rev-parse", plan.Arguments);
        Assert.Contains("HEAD", plan.Arguments);
        // Auth header still prepended
        Assert.Equal(AuthOption, plan.Arguments[0]);
    }

    [Fact]
    public void Raw_Rejects_Empty_Args()
    {
        Assert.Throws<ArgumentException>(() => AdoGit.Raw(FakeTool(), FakePat()));
    }

    // ---- WorkingDirectory + env ----

    [Fact]
    public void WorkingDirectory_Propagates()
    {
        var plan = AdoGit.Fetch(FakeTool(), FakePat(), s => s.SetWorkingDirectory("/repo"));
        Assert.Equal("/repo", plan.WorkingDirectory);
    }

    [Fact]
    public void Executable_Matches_Tool_Path()
    {
        // AbsolutePath normalization differs by OS (Windows resolves "/fake/git" to
        // "C:\fake\git"); we assert the basename rather than the full string.
        var plan = AdoGit.Fetch(FakeTool(), FakePat());
        Assert.EndsWith("git", plan.Executable.TrimEnd(System.IO.Path.DirectorySeparatorChar));
    }
}
