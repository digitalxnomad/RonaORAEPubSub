using FluentAssertions;
using Xunit;

namespace PubSubApp.Tests;

public class SimpleLoggerTests
{
    private const string ProjectId = "prj-n-mime-app-f41w";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void BuildLogFilePath_EmptyPath_ReturnsDeployedDefault(string? path)
    {
        string result = SimpleLogger.BuildLogFilePath(path, ProjectId);

        result.Should().Be($"c:\\opt\\transactiontree\\pubsub\\log\\pubsub_{ProjectId}.log");
    }

    [Fact]
    public void BuildLogFilePath_DirectoryPath_ReturnsPubSubLogInDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pubsub-logtest");

        string result = SimpleLogger.BuildLogFilePath(dir, ProjectId);

        result.Should().Be(Path.Combine(dir, $"pubsub_{ProjectId}.log"));
    }

    [Fact]
    public void BuildLogFilePath_DirectoryPathWithTrailingSeparator_ReturnsPubSubLogInDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pubsub-logtest") + Path.DirectorySeparatorChar;

        string result = SimpleLogger.BuildLogFilePath(dir, ProjectId);

        result.Should().Be(Path.Combine(dir, $"pubsub_{ProjectId}.log"));
    }

    [Fact]
    public void BuildLogFilePath_FilePath_AppendsProjectIdBeforeExtension()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pubsub-logtest");

        string result = SimpleLogger.BuildLogFilePath(Path.Combine(dir, "custom.txt"), ProjectId);

        result.Should().Be(Path.Combine(dir, $"custom_{ProjectId}.txt"));
    }
}
