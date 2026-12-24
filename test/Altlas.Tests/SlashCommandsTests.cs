using Altlas.Host.Commands;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The shared slash-command catalogue is the one source of names, aliases and help text for
/// both front ends. These tests pin the invariants that keep the two in lockstep.
/// </summary>
public class SlashCommandsTests
{
    [Fact]
    public void Names_AreUniqueAcrossCommandsAndAliases()
    {
        var names = SlashCommands.All.SelectMany(command => command.Names).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Resolve_FindsEveryNameAndAlias()
    {
        foreach (var command in SlashCommands.All)
        {
            foreach (var name in command.Names)
                Assert.Same(command, SlashCommands.Resolve(name));
        }
    }

    [Fact]
    public void Resolve_IsCaseInsensitive()
    {
        Assert.Same(SlashCommands.Model, SlashCommands.Resolve("MODEL"));
        Assert.Same(SlashCommands.Model, SlashCommands.Resolve("M"));
    }

    [Fact]
    public void Resolve_ReturnsNullForUnknownName()
    {
        Assert.Null(SlashCommands.Resolve("definitely-not-a-command"));
    }
}
