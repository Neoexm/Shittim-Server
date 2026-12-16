using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shittim_Server.Controllers.SDK;
using Xunit;

namespace Shittim_Server.Tests;

public class IasPrimaryLinkTests
{
    [Fact]
    public async Task PrimaryLinkKeepsTheLoginTicket()
    {
        var controller = new IasController(NullLogger<IasController>.Instance);
        var loginContext = new DefaultHttpContext();
        loginContext.Request.Method = "POST";
        loginContext.Request.Path = "/ias/live/public/v2/login/link";
        loginContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"link_platform_token\":\"primary-link-test\"}"));
        controller.ControllerContext = new ControllerContext { HttpContext = loginContext };
        var login = await ReadJson(await controller.LoginLink());

        var primaryContext = new DefaultHttpContext();
        primaryContext.Request.Method = "GET";
        primaryContext.Request.Path = "/ims/v1/link/account/platform/primary";
        controller.ControllerContext = new ControllerContext { HttpContext = primaryContext };
        var primary = await ReadJson(controller.LinkAccountPrimary());

        Assert.Equal(login.GetProperty("web_token").GetString(), primary.GetProperty("web_token").GetString());
        Assert.Equal(login.GetProperty("ticket").GetString(), primary.GetProperty("ticket").GetString());
        Assert.Equal(login.GetProperty("web_token").GetString(), primary.GetProperty("token").GetString());
    }

    private static async Task<JsonElement> ReadJson(IResult result)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return JsonDocument.Parse(context.Response.Body).RootElement.Clone();
    }
}
