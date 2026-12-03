using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace KJWebsite.BuildingBlocks.UnitTests;

public sealed class ApiErrorInvalidTests
{
    private const string Message = "This field is missing or invalid.";

    private static async Task<(int Status, JsonElement Body)> RunAsync(IEnumerable<string> fields, string? detail = null)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/api/v1/things";
        using var body = new MemoryStream();
        context.Response.Body = body;

        await ApiError.Invalid(context, fields, detail).ExecuteAsync(context);

        body.Position = 0;
        using var document = await JsonDocument.ParseAsync(body);
        return (context.Response.StatusCode, document.RootElement.Clone());
    }

    [Fact]
    public void TheSharedMessageIsExactlyWhatTheFrontendMatches()
    {
        Assert.Equal("This field is missing or invalid.", ApiError.InvalidFieldMessage);
    }

    [Fact]
    public async Task OneFieldGivesTheSentenceAndAOneKeyMap()
    {
        var (status, body) = await RunAsync(["amount"]);

        Assert.Equal(400, status);
        Assert.Equal("Invalid fields: amount.", body.GetProperty("detail").GetString());
        Assert.Equal("VALIDATION_ERROR", body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("Invalid fields: amount.", body.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("urn:kjwebsite:error:validation-error", body.GetProperty("type").GetString());
        Assert.Equal(400, body.GetProperty("status").GetInt32());
        Assert.Equal("""{"amount":["This field is missing or invalid."]}""", body.GetProperty("errors").GetRawText());
    }

    [Fact]
    public async Task SeveralFieldsAreListedInOrderInBothTheSentenceAndTheMap()
    {
        var (_, body) = await RunAsync(["currency", "amount", "method"]);

        Assert.Equal("Invalid fields: currency, amount, method.", body.GetProperty("detail").GetString());
        Assert.Equal(["currency", "amount", "method"], body.GetProperty("errors").EnumerateObject().Select(p => p.Name));
        Assert.All(body.GetProperty("errors").EnumerateObject(), p => Assert.Equal([Message], p.Value.EnumerateArray().Select(v => v.GetString())));
    }

    [Fact]
    public async Task DuplicatesCollapseKeepingFirstSeenOrder()
    {
        var (_, body) = await RunAsync(["b", "a", "b", "a", "c"]);

        Assert.Equal("Invalid fields: b, a, c.", body.GetProperty("detail").GetString());
        Assert.Equal(["b", "a", "c"], body.GetProperty("errors").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task DottedAndCamelCaseKeysKeepTheirSpelling()
    {
        var (_, body) = await RunAsync(["valuation.basis", "designationId", "donor.email", "Idempotency-Key"]);

        Assert.Equal(["valuation.basis", "designationId", "donor.email", "Idempotency-Key"], body.GetProperty("errors").EnumerateObject().Select(p => p.Name));
        Assert.Equal("Invalid fields: valuation.basis, designationId, donor.email, Idempotency-Key.", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AnEmptyListHasNoErrorsMember()
    {
        var (status, body) = await RunAsync([]);

        Assert.Equal(400, status);
        Assert.False(body.TryGetProperty("errors", out _));
        Assert.Equal("Invalid fields: .", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AGivenDetailIsKeptWordForWordWhileTheMapUsesTheBareFieldNames()
    {
        var (_, body) = await RunAsync(["reason"], "Invalid fields: reason (3-500 characters).");

        Assert.Equal("Invalid fields: reason (3-500 characters).", body.GetProperty("detail").GetString());
        Assert.Equal("""{"reason":["This field is missing or invalid."]}""", body.GetProperty("errors").GetRawText());
    }

    [Fact]
    public async Task EveryOtherMemberMatchesThePlainErrorResponse()
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var plainContext = new DefaultHttpContext { RequestServices = services };
        plainContext.Request.Path = "/api/v1/things";
        using var plainBody = new MemoryStream();
        plainContext.Response.Body = plainBody;
        await ApiError.Create(plainContext, 400, "VALIDATION_ERROR", "Invalid fields: amount.").ExecuteAsync(plainContext);
        plainBody.Position = 0;
        using var plain = await JsonDocument.ParseAsync(plainBody);

        var (_, body) = await RunAsync(["amount"]);

        var withoutErrors = body.EnumerateObject().Where(p => p.Name != "errors").ToDictionary(p => p.Name, p => p.Value.GetRawText());
        var expected = plain.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText());
        Assert.Equal(expected, withoutErrors);
    }
}
