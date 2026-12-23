using Altlas.Core;

namespace Altlas.Tests;

public class AgentsMdLoaderTests
{
    [Fact]
    public void LoadInstructions_NoFile_ReturnsEmpty()
    {
        var dir = Directory.CreateTempSubdirectory("altlas-no-agents-");
        try
        {
            Assert.Equal(string.Empty, AgentsMdLoader.LoadInstructions(dir.FullName));
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [Fact]
    public void LoadInstructions_FindsFileInWorkingDirectory()
    {
        var dir = Directory.CreateTempSubdirectory("altlas-agents-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "AGENTS.md"), "Always use tabs.");

            Assert.Equal("Always use tabs.", AgentsMdLoader.LoadInstructions(dir.FullName));
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [Fact]
    public void LoadInstructions_ClosestFileTakesPrecedence()
    {
        var root = Directory.CreateTempSubdirectory("altlas-agents-root-");
        var nested = Path.Combine(root.FullName, "src", "app");
        Directory.CreateDirectory(nested);
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "AGENTS.md"), "Root instruction.");
            File.WriteAllText(Path.Combine(nested, "AGENTS.md"), "Nested instruction.");

            var result = AgentsMdLoader.LoadInstructions(nested);

            // Root content first, nested appended last (closest wins).
            Assert.Contains("Root instruction.", result);
            Assert.Contains("Nested instruction.", result);
            Assert.True(result.IndexOf("Nested instruction.") > result.IndexOf("Root instruction."));
        }
        finally
        {
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public void LoadInstructions_NestedOnly_FindsAncestorFile()
    {
        var root = Directory.CreateTempSubdirectory("altlas-agents-ancestor-");
        var nested = Path.Combine(root.FullName, "src", "app");
        Directory.CreateDirectory(nested);
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "AGENTS.md"), "Ancestor instruction.");

            Assert.Equal("Ancestor instruction.", AgentsMdLoader.LoadInstructions(nested));
        }
        finally
        {
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public void LoadInstructions_TruncatesOversizedFile()
    {
        var dir = Directory.CreateTempSubdirectory("altlas-agents-huge-");
        try
        {
            var huge = new string('x', 64 * 1024);
            File.WriteAllText(Path.Combine(dir.FullName, "AGENTS.md"), huge);

            var result = AgentsMdLoader.LoadInstructions(dir.FullName);

            Assert.Contains("truncated", result);
            Assert.True(result.Length < huge.Length + 200);
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }
}
