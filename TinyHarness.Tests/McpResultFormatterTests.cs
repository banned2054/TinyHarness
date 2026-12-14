using ModelContextProtocol.Protocol;
using System.Text.Json;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.McpClient;

namespace TinyHarness.Tests;

public class McpResultFormatterTests
{
    private static readonly ExternalCallTarget Target = new("reference", "search", new Uri("https://mcp.example.invalid/mcp"));

    [Test]
    public void OrdinaryCredentialEchoKeepsServerStatusAndOmitsProtectedJson()
    {
        const string secret = "synthetic-token";
        using var json = JsonDocument.Parse("""{"nested":["synthetic\u002Dtoken"]}""");
        var response = new CallToolResult
        {
            Content = [new TextContentBlock { Text = secret }],
            StructuredContent = json.RootElement
        };
        var result = McpResultFormatter.Format(Target, response, new McpCredentialFilter(secret), 4096);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.OutputTruncated, Is.True);
        Assert.That(result.Content, Does.Contain("[redacted]").And.Contain("structuredContent omitted"));
        Assert.That(result.Content, Does.Not.Contain("synthetic").And.Not.Contain("nested"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NullContentBlock_RejectsTheWholeResult(bool isError)
    {
        var response = new CallToolResult { Content = [new TextContentBlock { Text = "private payload" }, null!], IsError = isError };

        var error = TestAssert.Throws<InvalidDataException>(() => McpResultFormatter.Format(Target, response,
                                                                                            McpCredentialFilter.None, 1024));
        Assert.That(error.Message, Does.Contain("invalid content").And.Not.Contain("private payload"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OversizeStructuredContent_OmitsTheWholeJsonAndKeepsTheServerStatus(bool isError)
    {
        const int budget = 700;
        using var document = JsonDocument.Parse("{\"payload\":\"" + new string('x', 1024) + "\",\"missing\":null}");
        var response = new CallToolResult
        {
            Content           = [new TextContentBlock { Text = "summary from the server" }],
            StructuredContent = document.RootElement,
            IsError           = isError
        };

        var result = McpResultFormatter.Format(Target, response, McpCredentialFilter.None, budget);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.EqualTo(!isError));
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.OutputTruncated, Is.True);
            Assert.That(result.Content, Does.Contain("summary from the server"));
            Assert.That(result.Content, Does.Contain("[structuredContent omitted:").And.Contain("do not fit the result budget"));
            Assert.That(result.Content, Does.Not.Contain("[structuredContent]\n").And.Not.Contain("\"payload\""));
            Assert.That(result.Content.Length, Is.LessThanOrEqualTo(budget));
        });
    }

    [TestCase("null")]
    [TestCase("""{"nested":[null,{"count":3}]}""")]
    public void StructuredContentWithinBudget_PreservesCompleteJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var response = new CallToolResult { Content = [], StructuredContent = document.RootElement };

        var result = McpResultFormatter.Format(Target, response, McpCredentialFilter.None, 1024);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.OutputTruncated, Is.False);
            Assert.That(result.Content, Does.EndWith("\n[structuredContent]\n" + json));
        });
    }
}
