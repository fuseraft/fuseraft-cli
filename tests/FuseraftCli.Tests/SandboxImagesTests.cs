using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class SandboxImagesTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-images-");

    public void Dispose() => _dir.Delete(recursive: true);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_dir.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void The_dev_containers_image_is_used()
    {
        Write(".devcontainer/devcontainer.json", """
            // VS Code writes comments and trailing commas
            {
              "name": "api",
              "image": "mcr.microsoft.com/devcontainers/java:21", // the JDK this project builds with
              "features": {},
            }
            """);

        Assert.Equal(("mcr.microsoft.com/devcontainers/java:21", ".devcontainer/devcontainer.json", false),
            SandboxImages.Choose(null, _dir.FullName));
    }

    [Fact]
    public void A_dev_container_file_at_the_root_counts_too()
    {
        Write(".devcontainer.json", """{ "image": "ruby:3.3" }""");

        Assert.Equal("docker.io/library/ruby:3.3", SandboxImages.Choose(null, _dir.FullName).Image);
    }

    [Fact]
    public void A_configured_image_wins_over_the_dev_container()
    {
        Write(".devcontainer/devcontainer.json", """{ "image": "ruby:3.3" }""");

        Assert.Equal(("docker.io/library/node:20", "configured", false), SandboxImages.Choose(" node:20 ", _dir.FullName));
    }

    [Fact]
    public void A_dev_container_built_from_a_Dockerfile_falls_back_and_says_why()
    {
        Write(".devcontainer/devcontainer.json", """{ "build": { "dockerfile": "Dockerfile" } }""");

        var (image, reason, general) = SandboxImages.Choose(null, _dir.FullName);

        Assert.Equal(SandboxImages.General, image);
        Assert.True(general);
        Assert.Contains("names no image", reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    public void Without_a_usable_dev_container_the_general_image_is_used(string devcontainer)
    {
        Write("package.json", "{}");
        if (devcontainer.Length > 0) Write(".devcontainer/devcontainer.json", devcontainer);

        var (image, _, general) = SandboxImages.Choose(null, _dir.FullName);

        Assert.Equal(SandboxImages.General, image);
        Assert.True(general);
    }

    [Theory]
    [InlineData("node:20", "docker.io/library/node:20")]
    [InlineData("bitnami/redis", "docker.io/bitnami/redis")]
    [InlineData("ghcr.io/acme/build:1", "ghcr.io/acme/build:1")]
    [InlineData("localhost/mine", "localhost/mine")]
    [InlineData("registry:5000/team/img", "registry:5000/team/img")]
    public void Short_names_are_read_as_docker_reads_them(string image, string qualified)
    {
        Assert.Equal(qualified, SandboxImages.Qualify(image));
    }
}
