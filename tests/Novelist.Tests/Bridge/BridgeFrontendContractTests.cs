using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Tests.Bridge;

public sealed class BridgeFrontendContractTests
{
    [Fact]
    public void BackendCompatibilityAppMethodsAreNonEmptyAndDistinct()
    {
        var methods = BridgeCompatibilityAppMethods.MethodNames;
        Assert.NotEmpty(methods);
        Assert.Equal(methods.Count, methods.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("GetAppConfig", methods);
        Assert.Contains("GetNovels", methods);
    }

    [Fact]
    public void BackendRuntimeMethodsAreNonEmptyAndDistinct()
    {
        var methods = BridgeRuntimeMethodNames.All;
        Assert.NotEmpty(methods);
        Assert.Equal(methods.Count, methods.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(BridgeRuntimeMethodNames.WindowMinimize, methods);
        Assert.Contains(BridgeRuntimeMethodNames.ShellOpenExternal, methods);
    }

    [Fact]
    public void FeatureFamilyRegistryContainsDistinctSnakeCaseEntries()
    {
        var families = ReferenceCorpusFeatureFamilies.All;
        Assert.NotEmpty(families);
        Assert.Equal(families.Count, families.Distinct(StringComparer.Ordinal).Count());
        Assert.All(families, family => Assert.Matches(@"^[a-z_]+$", family));
    }

    [Theory]
    [InlineData("GetNovels")]
    [InlineData("SearchAll")]
    [InlineData("DiscoverModels")]
    public async Task RepresentativeAppRequestsFailFastAsNotImplemented(string method)
    {
        var dispatcher = new BridgeDispatcher()
            .RegisterDefaultNovelistHandlers(new RecordingRuntimeHost());

        var result = await dispatcher.DispatchAsync($$"""
            {
              "kind": "request",
              "id": "req_{{method}}",
              "method": "{{method}}",
              "payload": { "args": [] }
            }
            """);

        using var json = ParseOutbound(result);
        var error = AssertBridgeError(json.RootElement, $"req_{method}", BridgeErrorCodes.MethodNotImplemented);
        Assert.Equal(method, error.GetProperty("details").GetProperty("method").GetString());
    }

    [Theory]
    [InlineData(BridgeRuntimeMethodNames.WindowMinimize)]
    [InlineData(BridgeRuntimeMethodNames.WindowToggleMaximize)]
    [InlineData(BridgeRuntimeMethodNames.WindowIsMaximized)]
    [InlineData(BridgeRuntimeMethodNames.AppQuit)]
    public async Task RepresentativeRuntimeRequestsAreRegistered(string method)
    {
        var dispatcher = new BridgeDispatcher()
            .RegisterDefaultNovelistHandlers(new RecordingRuntimeHost());

        var result = await dispatcher.DispatchAsync($$"""
            {
              "kind": "request",
              "id": "req_runtime",
              "method": "{{method}}",
              "payload": {}
            }
            """);

        using var json = ParseOutbound(result);
        Assert.Equal("response", json.RootElement.GetProperty("kind").GetString());
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task RepresentativeOpenExternalRequestUsesBackendHttpsValidation()
    {
        var runtime = new RecordingRuntimeHost();
        var dispatcher = new BridgeDispatcher()
            .RegisterDefaultNovelistHandlers(runtime);

        var result = await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_open_external",
              "method": "runtime.shell.openExternal",
              "payload": { "url": "https://example.com/path" }
            }
            """);

        using var json = ParseOutbound(result);
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(new Uri("https://example.com/path"), runtime.LastOpenedUrl);
    }

    [Fact]
    public void ChapterContentBaselineHashMatchesKnownFnv1aVectors()
    {
        // U1：a/foobar 为 FNV-1a 32 公开标准向量，保证章节内容保存基线哈希稳定一致。
        Assert.Equal("fnv1a:811c9dc5:0", ChapterContentBaselineHash.Compute(""));
        Assert.Equal("fnv1a:e40c292c:1", ChapterContentBaselineHash.Compute("a"));
        Assert.Equal("fnv1a:bf9cf968:6", ChapterContentBaselineHash.Compute("foobar"));
        Assert.Equal("fnv1a:acfae772:6", ChapterContentBaselineHash.Compute("第一章 初雪"));
    }

    private static JsonDocument ParseOutbound(BridgeDispatchResult result)
    {
        Assert.Null(result.CancelRequestId);
        Assert.False(string.IsNullOrWhiteSpace(result.OutboundJson));
        return JsonDocument.Parse(result.OutboundJson);
    }

    private static JsonElement AssertBridgeError(JsonElement root, string expectedId, string expectedCode)
    {
        Assert.Equal("response", root.GetProperty("kind").GetString());
        Assert.Equal(expectedId, root.GetProperty("id").GetString());
        Assert.False(root.GetProperty("ok").GetBoolean());
        var error = root.GetProperty("error");
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        return error;
    }

    private sealed class RecordingRuntimeHost : IBridgeRuntimeHost
    {
        public Uri? LastOpenedUrl { get; private set; }

        public ValueTask MinimizeWindowAsync(CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask ToggleMaximizeWindowAsync(CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> IsWindowMaximizedAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(false);
        }

        public ValueTask<WindowSettingsPayload> GetWindowBoundsAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new WindowSettingsPayload(160, 120, 1280, 840, false));
        }

        public ValueTask QuitApplicationAsync(CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OpenExternalAsync(Uri url, CancellationToken cancellationToken)
        {
            LastOpenedUrl = url;
            return ValueTask.CompletedTask;
        }
    }
}
