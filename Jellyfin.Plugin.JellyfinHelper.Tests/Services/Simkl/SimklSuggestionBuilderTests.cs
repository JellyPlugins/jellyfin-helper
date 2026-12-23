using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>Which watched titles suggestions are based on, and how the suggestions are ordered.</summary>
public sealed class SimklSuggestionBuilderTests
{
    [Fact]
    public void Interleave_TakesTurnsUntilEveryListIsEmpty()
    {
        Assert.Equal(["a", "x", "b", "c"], SimklSuggestionBuilder.Interleave<string>(["a", "b", "c"], ["x"]));
        Assert.Equal(["x"], SimklSuggestionBuilder.Interleave<string>([], ["x"], []));
        Assert.Empty(SimklSuggestionBuilder.Interleave<string>());
    }
}
