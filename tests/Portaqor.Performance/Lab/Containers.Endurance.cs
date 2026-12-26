namespace Portaqor.Performance.Lab;

internal sealed partial class Containers
{
    /// <summary>The control address of the fake Dataverse as the containers of the network reach it.</summary>
    public const string DataverseControl = "http://dataverse:9000";

    /// <summary>A role of the lab's own image that stays up, reachable as <paramref name="alias"/> in the network. Returns its address from this machine.</summary>
    public async Task<Uri> StartRoleAsync(string alias, int port, IReadOnlyList<string> command)
    {
        await DockerAsync(["run", "-d", "--name", Track(alias), "--network", _network, "--network-alias", alias, "-p", $"127.0.0.1::{port}",
            "--log-opt", "max-size=20m", "-v", $"{Path.Combine(Folder, "load")}:/load:ro", _image, .. command]);
        var address = await PortAsync(alias, port);
        await WaitAsync(alias, new Uri(address, "/ready"));
        return address;
    }

    /// <summary>A command inside a container, and what it wrote.</summary>
    public Task<string> ExecAsync(string alias, params string[] command) => DockerAsync(["exec", _prefix + alias, .. command]);

    /// <summary>Stops a container cleanly and starts it again.</summary>
    public Task RestartAsync(string alias) => DockerAsync("restart", "-t", "60", _prefix + alias);
}
