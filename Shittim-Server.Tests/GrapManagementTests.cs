using Microsoft.Extensions.Logging.Abstractions;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

public class GrapManagementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-grap-{Guid.NewGuid():N}");
    private readonly string? _oldEnabled = Environment.GetEnvironmentVariable("SHITTIM_AUTO_MANAGE_GRAP64");
    private readonly string? _oldPath = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_PATH");
    private readonly string? _oldStubPath = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_STUB_PATH");

    public GrapManagementTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_MANAGE_GRAP64", "false");
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_PATH", Path.Combine(_dir, "grap64.dll"));
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_STUB_PATH", Path.Combine(_dir, "stub.dll"));
    }

    [Fact]
    public async Task DisabledManagementRestoresTheBundledStub()
    {
        var path = Path.Combine(_dir, "grap64.dll");
        var original = new byte[] { 1, 2, 3, 4 };
        var stub = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(path + ".bak", original);
        File.WriteAllBytes(path, stub);
        File.WriteAllBytes(Path.Combine(_dir, "stub.dll"), stub);

        await new ClientGrap64ManagementService(NullLogger<ClientGrap64ManagementService>.Instance).StartAsync(CancellationToken.None);

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public async Task DisabledManagementLeavesAnUnknownDllAlone()
    {
        var path = Path.Combine(_dir, "grap64.dll");
        var original = new byte[] { 1, 2, 3, 4 };
        var unknown = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(path + ".bak", original);
        File.WriteAllBytes(path, unknown);
        File.WriteAllBytes(Path.Combine(_dir, "stub.dll"), new byte[] { 9, 8, 7 });

        await new ClientGrap64ManagementService(NullLogger<ClientGrap64ManagementService>.Instance).StartAsync(CancellationToken.None);

        Assert.Equal(unknown, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_MANAGE_GRAP64", _oldEnabled);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_PATH", _oldPath);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GRAP64_STUB_PATH", _oldStubPath);
        Directory.Delete(_dir, true);
    }
}
