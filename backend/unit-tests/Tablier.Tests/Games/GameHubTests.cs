using Microsoft.AspNetCore.Http;
using Tablier.Games;

namespace Tablier.Tests.Games;

public class GameHubTests
{
    [Fact]
    public void ParseGameId_MissingQueryParameter_ReturnsNull()
    {
        var httpContext = new DefaultHttpContext();

        Assert.Null(GameHub.ParseGameId(httpContext));
    }

    [Fact]
    public void ParseGameId_MalformedValue_ReturnsNull()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?gameId=not-a-guid");

        Assert.Null(GameHub.ParseGameId(httpContext));
    }
}
