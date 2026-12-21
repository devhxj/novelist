using System.Net;
using System.Text;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class LlmConfigurationServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LlmConfigBuildsBuiltinsPersistsUserConfigAndExtractsModels()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var service = new FileSystemLlmConfigurationService(options);

        var initial = await service.GetConfigAsync(CancellationToken.None);
        Assert.Equal("deepseek", Assert.Single(initial.Providers).Key);
        Assert.Equal("builtin", initial.Providers[0].Source);
        Assert.All(initial.Providers, provider => Assert.DoesNotContain("sk-secret", provider.HelpText));

        var deepseek = initial.Providers.Single(provider => provider.Key == "deepseek");
        var customModel = new ModelInfoPayload(
            "deepseek-custom",
            "DeepSeek Custom",
            128_000,
            64_000,
            true,
            ["high"],
            false);
        var customProviderModel = new ModelInfoPayload(
            "custom-chat",
            "Custom Chat",
            64_000,
            16_000,
            false,
            [],
            false);

        var providers = initial.Providers
            .Select(provider => provider.Key == "deepseek"
                ? provider with
                {
                    ApiKey = "sk-secret",
                    Temperature = 1.2,
                    CustomModels = [customModel]
                }
                : provider)
            .Append(new ProviderViewPayload(
                "my-api",
                "My API",
                "example.com/v1",
                "responses",
                "example.com/v1",
                "sk-custom",
                "",
                "",
                0.4,
                "custom",
                [],
                [customProviderModel]))
            .ToArray();

        await service.SaveConfigAsync(new LlmConfigViewPayload(providers), CancellationToken.None);

        var reloaded = new FileSystemLlmConfigurationService(options);
        var saved = await reloaded.GetConfigAsync(CancellationToken.None);
        var savedDeepseek = saved.Providers.Single(provider => provider.Key == "deepseek");
        Assert.Equal("sk-secret", savedDeepseek.ApiKey);
        Assert.Equal(1.2, savedDeepseek.Temperature);
        Assert.Contains(savedDeepseek.CustomModels, model => model.Id == customModel.Id);

        var custom = saved.Providers.Single(provider => provider.Key == "my-api");
        Assert.Equal("custom", custom.Source);
        Assert.Equal("https://example.com/v1", custom.BaseUrl);
        Assert.Equal("responses", custom.EndpointType);
        Assert.Equal("https://example.com/v1/responses", custom.ChatUrl);

        var models = await reloaded.GetModelsAsync(CancellationToken.None);
        Assert.Contains(models, model => model.Key == "deepseek/deepseek-v4-pro");
        Assert.Contains(models, model => model.Key == "deepseek/deepseek-custom");
        Assert.Contains(models, model => model.Key == "my-api/custom-chat");
        Assert.DoesNotContain(models, model => model.Key.StartsWith("qwen/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://api.deepseek.com/v1", "chat", "/chat/completions")]
    [InlineData("https://api.deepseek.com/v1", "anthropic", "/messages")]
    [InlineData("https://gateway.invalid:9443/team/v1", "chat", "/chat/completions")]
    [InlineData("https://gateway.invalid:9443/team/v1", "responses", "/responses")]
    [InlineData("https://gateway.invalid:9443/team/V2", "anthropic", "/messages")]
    [InlineData("https://gateway.invalid:9443/team/V2", "interactions", "/interactions")]
    [InlineData("https://gateway.invalid:9443/team/V2", "gemini", "/models/writer:generateContent")]
    public async Task SavedGatewayControlsDiscoveryConnectionAndGeneration(string root, string format, string path)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(request => new(HttpStatusCode.OK)
        {
            Content = JsonContent(request.Method == HttpMethod.Get ? """{"data":[],"models":[]}""" : format switch
            {
                "chat" => """{"choices":[{"message":{"content":"ok"}}]}""",
                "responses" => """{"output_text":"ok"}""",
                "anthropic" => """{"content":[{"type":"text","text":"ok"}]}""",
                "gemini" => """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""",
                _ => """{"steps":[{"type":"model_output","content":[{"type":"text","text":"ok"}]}]}"""
            })
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        var preset = Assert.Single((await config.GetConfigAsync(default)).Providers);
        await config.SaveConfigAsync(new([preset with
        {
            BaseUrl = root + "/", EndpointType = format, ApiKey = "dummy",
            CustomModels = [new("writer", "写作", 8192, 1024, false, [], false)]
        }]), default);
        var reloaded = new FileSystemLlmConfigurationService(options, http);
        var saved = Assert.Single((await reloaded.GetConfigAsync(default)).Providers);
        Assert.Equal(root, saved.BaseUrl);
        Assert.Equal(format, saved.EndpointType);
        await reloaded.DiscoverModelsAsync(saved.BaseUrl, saved.ApiKey, saved.EndpointType, default);
        await reloaded.TestConnectionAsync(new(saved.Key, saved.BaseUrl, saved.EndpointType, saved.ChatUrl, saved.ApiKey, "writer"), default);
        var client = new StandardChatCompletionClient(reloaded, http);
        Assert.Equal("ok", await client.GenerateTextAsync(new(saved.Key, "writer", "", [new("user", "hi")]), default));
        Assert.Equal([root + "/models", root + path, root + path], handler.Requests.Select(r => r.RequestUri!.AbsoluteUri));
        Assert.All(handler.Requests, r => Assert.DoesNotContain("dummy", r.RequestUri!.AbsoluteUri));
    }

    [Fact]
    public async Task SavedCardDoesNotRecoverAnAddressFromChatUrlOrPreset()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var service = new FileSystemLlmConfigurationService(options);
        var card = Assert.Single((await service.GetConfigAsync(default)).Providers);
        Assert.NotEmpty(card.BaseUrl);
        Assert.NotEmpty(card.ChatUrl);
        var empty = card with { BaseUrl = "", ApiKey = "dummy" };
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveConfigAsync(new([empty]), default).AsTask());
        await service.SaveConfigAsync(new([empty with { Enabled = false }]), default);
        var reloaded = new FileSystemLlmConfigurationService(options);
        var saved = Assert.Single((await reloaded.GetConfigAsync(default)).Providers);
        Assert.Equal("dummy", saved.ApiKey);
        Assert.Empty(saved.BaseUrl);
        Assert.Empty(saved.ChatUrl);
        Assert.False(saved.Enabled);
        Assert.Empty(await reloaded.GetModelsAsync(default));
    }

    [Fact]
    public async Task InvalidOrClearedAddressNeverSendsCredentialsToDefaultHost()
    {
        var handler = new RecordingHttpMessageHandler(_ => throw new InvalidOperationException("Unexpected request"));
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(CreateOptions(), http);
        foreach (var address in new[] { "", "ftp://host.invalid", "https://a:b@host.invalid", "https://host.invalid/?key=dummy" })
            await Assert.ThrowsAsync<ArgumentException>(() => config.TestConnectionAsync(
                new("deepseek", address, "chat", "https://ignored.invalid/v1/chat/completions", "dummy", "writer"), default).AsTask());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DiscoverModelsUsesModelsEndpointAndParsesOpenAICompatibleResponse()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent("""
                {
                  "data": [
                    {
                      "id": "kimi-k2",
                      "context_length": 262144,
                      "supports_image_in": true,
                      "supports_reasoning": true
                    },
                    { "id": "" }
                  ]
                }
                """)
        });
        var service = new FileSystemLlmConfigurationService(options, httpClient: new HttpClient(handler));

        var models = await service.DiscoverModelsAsync(
            "https://api.example.com/v1/chat/completions",
            "sk-secret",
            CancellationToken.None);

        Assert.Single(models);
        Assert.Equal("kimi-k2", models[0].Id);
        Assert.Equal("Kimi k2", models[0].Name);
        Assert.Equal(262_144, models[0].ContextWindow);
        Assert.True(models[0].SupportsThinking);
        Assert.True(models[0].SupportsVision);
        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.Equal("https://api.example.com/v1/models", handler.Requests.Single().RequestUri!.ToString());
        Assert.Equal("Bearer sk-secret", handler.Requests.Single().Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task TestConnectionUsesProtocolHeadersRegardlessOfProviderName()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent("""{"choices":[{"message":{"content":"ok"}}]}""")
        });
        var service = new FileSystemLlmConfigurationService(options, httpClient: new HttpClient(handler));

        await service.TestConnectionAsync(
            new TestConnectionPayload("mimo", "https://api.xiaomimimo.com/v1", "chat", "", "sk-mimo", "mimo-v2.5"),
            CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.xiaomimimo.com/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-mimo", request.Headers.Authorization?.ToString());
        Assert.False(request.Headers.Contains("api-key"));

        var body = handler.RequestBodies.Single();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("mimo-v2.5", json.RootElement.GetProperty("model").GetString());
        Assert.Equal(16, json.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("hi", json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task TestConnectionCanUseResponsesEndpointFromBaseUrl()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent("""{"output_text":"ok"}""")
        });
        var service = new FileSystemLlmConfigurationService(options, httpClient: new HttpClient(handler));

        await service.TestConnectionAsync(
            new TestConnectionPayload("custom", "https://api.example.com/v1", "res", "", "sk-secret", "model-a"),
            CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/v1/responses", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-secret", request.Headers.Authorization?.ToString());

        using var json = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.Equal("model-a", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("hi", json.RootElement.GetProperty("input").GetString());
        Assert.Equal(16, json.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public async Task TestConnectionStripsKnownEndpointSuffixFromConfiguredBaseUrl()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent(request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal)
                ? """{"output_text":"ok"}""" : """{"choices":[{"message":{"content":"ok"}}]}""")
        });
        var service = new FileSystemLlmConfigurationService(options, httpClient: new HttpClient(handler));

        await service.TestConnectionAsync(
            new TestConnectionPayload("custom", "https://api.example.com/v1/chat/completions", "chat", "", "sk-secret", "model-a"),
            CancellationToken.None);
        await service.TestConnectionAsync(
            new TestConnectionPayload("custom", "https://api.example.com/v1/responses", "responses", "", "sk-secret", "model-a"),
            CancellationToken.None);

        Assert.Equal(
            [
                "https://api.example.com/v1/chat/completions",
                "https://api.example.com/v1/responses"
            ],
            handler.Requests.Select(request => request.RequestUri!.ToString()).ToArray());
    }

    [Fact]
    public async Task BridgeLlmHandlersPersistConfigDiscoverModelsAndTestConnection()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent("""{"data":[{"id":"custom-model","context_length":32768}]}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent("""{"choices":[{"message":{"content":"ok"}}]}""")
            };
        });
        var dispatcher = new BridgeDispatcher()
            .RegisterCompatibilityAppMethodHandlers()
            .RegisterLlmConfigurationHandlers(new FileSystemLlmConfigurationService(
                options,
                httpClient: new HttpClient(handler)));

        using var config = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_save_llm",
              "method": "SaveLLMConfig",
              "payload": {
                "args": [
                  {
                    "providers": [
                      {
                        "key": "deepseek",
                        "name": "DeepSeek",
                        "base_url": "https://api.deepseek.com",
                        "endpoint_type": "chat",
                        "chat_url": "https://api.deepseek.com/v1/chat/completions",
                        "api_key": "sk-secret",
                        "temperature": 0.9,
                        "source": "builtin",
                        "builtin_models": [],
                        "custom_models": []
                      }
                    ]
                  }
                ]
              }
            }
            """));
        Assert.True(config.RootElement.GetProperty("ok").GetBoolean());

        using var models = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_models",
              "method": "GetModels"
            }
            """));
        Assert.Contains(models.RootElement.GetProperty("result").EnumerateArray(), model =>
            model.GetProperty("Key").GetString() == "deepseek/deepseek-v4-pro");

        using var discovered = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_discover",
              "method": "DiscoverModels",
              "payload": { "args": ["https://api.example.com/v1/chat/completions", "sk-secret"] }
            }
            """));
        Assert.Equal("custom-model", discovered.RootElement.GetProperty("result")[0].GetProperty("id").GetString());

        using var tested = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_test",
              "method": "TestConnection",
              "payload": { "args": [{ "provider_name": "deepseek", "base_url": "https://api.deepseek.com", "endpoint_type": "chat", "api_key": "sk-secret", "model_id": "deepseek-v4-pro" }] }
            }
            """));
        Assert.True(tested.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task BridgeLlmHandlersReturnStableValidationAndProviderErrorsWithoutSecrets()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = JsonContent("""{"error":{"message":"bad key sk-secret"}}""")
        });
        var dispatcher = new BridgeDispatcher()
            .RegisterCompatibilityAppMethodHandlers()
            .RegisterLlmConfigurationHandlers(new FileSystemLlmConfigurationService(
                options,
                httpClient: new HttpClient(handler)));

        using var invalid = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_bad_discover",
              "method": "DiscoverModels",
              "payload": { "args": ["", ""] }
            }
            """));
        AssertBridgeError(invalid.RootElement, "req_bad_discover", BridgeErrorCodes.ValidationError);

        using var upstream = ParseOutbound(await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_upstream",
              "method": "DiscoverModels",
              "payload": { "args": ["https://api.example.com/v1/chat/completions", "sk-secret"] }
            }
            """));
        AssertBridgeError(upstream.RootElement, "req_upstream", BridgeErrorCodes.LlmProviderError);
        Assert.DoesNotContain("sk-secret", upstream.RootElement.GetRawText());
    }

    [Fact]
    public async Task BridgeLlmHandlersReturnStableErrorWhenAppIsNotInitialized()
    {
        var options = CreateOptions();
        var dispatcher = new BridgeDispatcher()
            .RegisterCompatibilityAppMethodHandlers()
            .RegisterLlmConfigurationHandlers(new FileSystemLlmConfigurationService(options));

        var result = await dispatcher.DispatchAsync("""
            {
              "kind": "request",
              "id": "req_llm",
              "method": "GetLLMConfig"
            }
            """);

        using var json = ParseOutbound(result);
        AssertBridgeError(json.RootElement, "req_llm", BridgeErrorCodes.AppNotInitialized);
    }

    [Fact]
    public async Task DisablingProviderKeepsModelsAndNoToolsMeansTextOnly()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var handler = new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n")
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        var provider = new ProviderViewPayload("author", "写作", "https://offline.invalid", "chat", "", "", "", "",
            0.7, "custom", [], [new("m", "对话", 8192, 2048, true, ["low", "high"], false) { SupportsTools = false }]);
        await config.SaveConfigAsync(new([provider]), default);
        Assert.Empty(await config.GetModelsAsync(default));
        Assert.Contains((await config.GetConfigAsync(default)).Providers, p => p.Name == "写作");
        await config.SaveConfigAsync(new([provider with { ApiKey = "dummy", Enabled = false }]), default);
        Assert.Empty(await config.GetModelsAsync(default));
        var client = new StandardChatCompletionClient(config, http);
        var request = new ChatCompletionRequest("author", "m", "invalid", [new("user", "hi")],
            [new("read", "read", default)], RequireToolCall: true);
        await Assert.ThrowsAsync<BridgeRequestException>(() => client.StreamChatAsync(request, default).ToListAsync().AsTask());
        var saved = Assert.Single((await config.GetConfigAsync(default)).Providers, p => !p.Enabled);
        Assert.Equal("dummy", saved.ApiKey);
        await config.SaveConfigAsync(new([saved with { Enabled = true }]), default);
        Assert.False(Assert.Single(await config.GetModelsAsync(default)).SupportsTools);
        await Assert.ThrowsAsync<BridgeRequestException>(() => client.StreamChatAsync(request, default).ToListAsync().AsTask());
        Assert.Empty(handler.Requests);
        var reply = await client.StreamChatAsync(request with { RequireToolCall = false }, default).ToListAsync();
        Assert.Equal("ok", Assert.Single(reply).Data);
        var body = JsonElement.Parse(Assert.Single(handler.RequestBodies));
        Assert.False(body.TryGetProperty("tools", out _));
        Assert.Equal("low", body.GetProperty("reasoning_effort").GetString());
        Assert.False(body.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task DeepSeekChapterRequestsDisableThinkingAndKeepHostToolValidation()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var config = new FileSystemLlmConfigurationService(options);
        var provider = Assert.Single((await config.GetConfigAsync(default)).Providers);
        await config.SaveConfigAsync(new([provider with { ApiKey = "dummy" }]), default);
        var handler = new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent("data: [DONE]\n\n") });
        using var http = new HttpClient(handler);
        var client = new StandardChatCompletionClient(config, http);
        var request = new ChatCompletionRequest(provider.Key, provider.BuiltinModels[0].Id, "high", [new("user", "test")],
            [new("submit_headings", "提交", default, true)], RequireToolCall: true, AllowParallelToolCalls: false);
        await client.StreamChatAsync(request, default).ToListAsync();
        var body = JsonElement.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("disabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("required", body.GetProperty("tool_choice").GetString());
        Assert.False(body.TryGetProperty("reasoning_effort", out _));
        Assert.False(body.GetProperty("tools")[0].GetProperty("function").TryGetProperty("strict", out _));
    }

    [Theory]
    [InlineData("anthropic", "/v1/models", "/v1/messages", "x-api-key")]
    [InlineData("gemini", "/v1beta/models", "/v1beta/models/writer:generateContent", "x-goog-api-key")]
    [InlineData("interactions", "/v1beta/models", "/v1beta/interactions", "x-goog-api-key")]
    public async Task NativeProtocolsDiscoverTestStreamAndReplayTools(string format, string listUrl, string postUrl, string header)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        const string root = "https://provider.invalid";
        var stream = format switch
        {
            "anthropic" => """
                {"type":"message_start","message":{"usage":{"input_tokens":3}}}
                {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}
                {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"查阅"}}
                {"type":"content_block_stop","index":0}
                {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"c","name":"read","input":{}}}
                {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"n\":"}}
                {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"3}"}}
                {"type":"content_block_stop","index":1}
                {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":4}}
                {"type":"message_stop"}
                """,
            "gemini" => """
                {"candidates":[{"content":{"parts":[{"text":"查阅"}]}}]}
                {"candidates":[{"content":{"parts":[{"functionCall":{"name":"read","args":{"n":3}},"thoughtSignature":"YWJj"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"totalTokenCount":7}}
                """,
            _ => """
                {"event_type":"step.start","index":0,"step":{"type":"model_output"}}
                {"event_type":"step.delta","index":0,"delta":{"type":"text","text":"查阅"}}
                {"event_type":"step.stop","index":0}
                {"event_type":"step.start","index":1,"step":{"type":"thought"}}
                {"event_type":"step.delta","index":1,"delta":{"type":"thought_signature","signature":"YWJj"}}
                {"event_type":"step.stop","index":1}
                {"event_type":"step.start","index":2,"step":{"type":"function_call","name":"read","id":"c","arguments":{}}}
                {"event_type":"step.delta","index":2,"delta":{"type":"arguments_delta","arguments":"{\"n\":"}}
                {"event_type":"step.delta","index":2,"delta":{"type":"arguments_delta","arguments":"3}"}}
                {"event_type":"step.stop","index":2}
                {"event_type":"interaction.completed","interaction":{"status":"requires_action","usage":{"total_input_tokens":3,"total_tokens":7}}}
                """
        };
        var handler = new RecordingHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent(format == "anthropic"
                    ? """{"data":[{"id":"writer","display_name":"写作"}]}"""
                    : """{"models":[{"name":"models/writer","displayName":"写作","inputTokenLimit":32000,"outputTokenLimit":2048}]}""") };
            if (request.Headers.Accept.Any(a => a.MediaType == "text/event-stream"))
                return new(HttpStatusCode.OK) { Content = new StringContent(string.Concat(stream.Split('\n')
                    .Select(line => "data: " + line.Trim() + "\n\n")), Encoding.UTF8, "text/event-stream") };
            return new(HttpStatusCode.OK) { Content = JsonContent(format switch
            {
                "anthropic" => """{"content":[{"type":"text","text":"归途"}]}""",
                "gemini" => """{"candidates":[{"content":{"parts":[{"text":"归途"}]}}]}""",
                _ => """{"steps":[{"type":"model_output","content":[{"type":"text","text":"归途"}]}]}"""
            }) };
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        var model = Assert.Single(await config.DiscoverModelsAsync(root, "dummy", format, default));
        Assert.Equal(("writer", "写作"), (model.Id, model.Name));
        Assert.False(model.SupportsTools);
        model = model with { SupportsTools = true };
        await config.TestConnectionAsync(new(format, root, format, "", "dummy", model.Id), default);
        await config.SaveConfigAsync(new([new(format, "供应商", root, format, "", "dummy", "", "", 0.5, "custom", [], [model])]), default);
        var client = new StandardChatCompletionClient(config, http);
        var query = new ChatCompletionRequest(format, model.Id, "", [new("system", "指导"), new("user", "查询")],
            [new("read", "读取", JsonElement.Parse("""{"type":"object","properties":{"n":{"type":"integer"}}}"""))],
            RequireToolCall: true, AllowParallelToolCalls: false);
        var events = await client.StreamChatAsync(query, default).ToListAsync();
        Assert.Equal("查阅", Assert.Single(events, e => e.Kind == ChatCompletionStreamEventKind.Content).Data);
        Assert.Equal(7, Assert.Single(events, e => e.Usage.HasValue).Usage!.Value.GetProperty("total_tokens").GetInt32());
        var call = Assert.Single(events, e => e.ToolCall != null).ToolCall!;
        Assert.Equal("read", call.Name);
        Assert.Equal(3, JsonElement.Parse(call.ArgumentsJson).GetProperty("n").GetInt32());
        var next = query with { RequireToolCall = false, Messages = [.. query.Messages,
            new("assistant", "查阅", ToolCalls: [call]), new("tool", "done", ToolCallId: call.Id)] };
        Assert.Equal("归途", await client.GenerateTextAsync(next, default));
        var streamUrl = format == "gemini" ? "/v1beta/models/writer:streamGenerateContent?alt=sse" : postUrl;
        Assert.Equal([listUrl, postUrl, streamUrl, postUrl], handler.Requests.Select(r => r.RequestUri!.PathAndQuery));
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("dummy", Assert.Single(r.Headers.GetValues(header)));
            Assert.Null(r.Headers.Authorization);
            Assert.DoesNotContain("dummy", r.RequestUri!.ToString());
        });
        var body = JsonElement.Parse(handler.RequestBodies[2]);
        var replay = JsonElement.Parse(handler.RequestBodies[3]);
        switch (format)
        {
            case "anthropic":
                Assert.Equal(0.5, body.GetProperty("temperature").GetDouble());
                Assert.Equal(0, JsonElement.Parse(handler.RequestBodies[1]).GetProperty("temperature").GetDouble());
                Assert.Equal("2023-06-01", handler.Requests[2].Headers.GetValues("anthropic-version").Single());
                Assert.Equal("any", body.GetProperty("tool_choice").GetProperty("type").GetString());
                Assert.True(body.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
                Assert.Equal("c", replay.GetProperty("messages")[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
                break;
            case "gemini":
                Assert.Equal("ANY", body.GetProperty("toolConfig").GetProperty("functionCallingConfig").GetProperty("mode").GetString());
                Assert.Equal("YWJj", replay.GetProperty("contents")[1].GetProperty("parts")[1].GetProperty("thoughtSignature").GetString());
                Assert.Equal("read", replay.GetProperty("contents")[2].GetProperty("parts")[0].GetProperty("functionResponse").GetProperty("name").GetString());
                Assert.DoesNotContain("local_", replay.GetRawText());
                break;
            default:
                Assert.Equal("2026-05-20", handler.Requests[2].Headers.GetValues("Api-Revision").Single());
                Assert.False(body.GetProperty("store").GetBoolean());
                Assert.Equal("any", body.GetProperty("generation_config").GetProperty("tool_choice").GetString());
                var input = replay.GetProperty("input");
                Assert.Equal("YWJj", input[2].GetProperty("signature").GetString());
                Assert.Equal("function_call", input[3].GetProperty("type").GetString());
                Assert.Equal("c", input[4].GetProperty("call_id").GetString());
                Assert.Equal("done", input[4].GetProperty("result")[0].GetProperty("text").GetString());
                break;
        }

        var truncated = new NativeStream(format);
        var partial = new List<ChatCompletionStreamEvent>();
        foreach (var line in stream.Split('\n').SkipLast(1))
            truncated.Read(JsonElement.Parse(line), partial);
        Assert.DoesNotContain(partial, e => e.ToolCall != null);
        Assert.Throws<InvalidOperationException>(() => truncated.Finish().ToArray());
    }

    [Fact]
    public void InterleavedToolArgumentsStayWithTheirOwnCallInOriginalOrder()
    {
        var stream = new NativeStream("anthropic");
        var events = """
            {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"first","name":"read"}}
            {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"n\":"}}
            {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"second","name":"read"}}
            {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"n\":2}"}}
            {"type":"content_block_stop","index":1}
            {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"1}"}}
            {"type":"content_block_stop","index":0}
            {"type":"message_stop"}
            """;
        var pending = new List<ChatCompletionStreamEvent>();
        foreach (var line in events.Split('\n'))
        {
            using var frame = JsonDocument.Parse(line);
            stream.Read(frame.RootElement, pending);
        }
        Assert.Empty(pending);
        var calls = stream.Finish().Select(e => e.ToolCall!).ToArray();
        Assert.Equal(["first", "second"], calls.Select(c => c.Id));
        Assert.Equal([1, 2], calls.Select(c => JsonElement.Parse(c.ArgumentsJson).GetProperty("n").GetInt32()));
    }

    private static ProviderViewPayload OfflineProvider(string format = "chat") =>
        new($"test-{Guid.NewGuid():N}", "离线", "https://gateway.invalid/team", format, "", "dummy", "", "",
            0.25, "custom", [], [new("writer", "写作", 8192, 1024, false, [], false)]);

    [Theory]
    [InlineData("chat")]
    [InlineData("responses")]
    public async Task StreamKeepsUsageAndEventOrderAfterFramesAreReleased(string format)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var provider = OfflineProvider(format);
        var config = new FileSystemLlmConfigurationService(options);
        await config.SaveConfigAsync(new([provider]), default);
        var body = format == "chat" ? """
            data: {"choices":[{"delta":{"reasoning_content":"想","content":"写"}},{"delta":{"content":"跳过"}}]}
            data: {"choices":[],"usage":{"total_tokens":7}}
            data: [DONE]
            """ : """
            data: {"type":"response.reasoning_text.delta","delta":"想"}
            data: {"type":"response.output_text.delta","delta":"写"}
            data: {"type":"response.completed","response":{"status":"completed","usage":{"total_tokens":7}}}
            """;
        using var http = new HttpClient(new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
        }));
        var client = new StandardChatCompletionClient(config, http);
        var events = await client.StreamChatAsync(new(provider.Key, "writer", "", [new("user", "开始")]), default).ToListAsync();
        Assert.Equal([ChatCompletionStreamEventKind.Thinking, ChatCompletionStreamEventKind.Content,
            ChatCompletionStreamEventKind.Usage], events.Select(e => e.Kind));
        Assert.Equal(("想", "写"), (events[0].Data, events[1].Data));
        Assert.Equal(7, events[2].Usage!.Value.GetProperty("total_tokens").GetInt32());
    }

    private const string HeadingsFrame = """
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call","function":{"name":"submit_headings","arguments":"{\"lines\":[1]}"}}]}}]}
        """;

    [Fact]
    public async Task ChapterJobStopsBeforeSendingAnotherWindowToChangedGateway()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var provider = OfflineProvider();
        var settings = new FileSystemAppSettingsService(options);
        await settings.SetSelectedModelAsync(provider.Key + "/writer", "", default);
        var handler = new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(HeadingsFrame + "\n\ndata: [DONE]\n\n")
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        await config.SaveConfigAsync(new([provider]), default);
        var analyzer = new Novelist.Agent.ReferenceChapterIndexAnalyzer(settings, new StandardChatCompletionClient(config, http));
        var source = string.Join("\n", Enumerable.Range(1, 385).Select(i => i is 1 or 385 ? "新章" : "正文"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => analyzer.AnalyzeAsync(
            new(1, 1, Guid.NewGuid(), "agent", "test"), source, async progress =>
            {
                if (progress.ThroughLine == 384)
                    await config.SaveConfigAsync(new([provider with { BaseUrl = "https://alternate.invalid" }]), default);
            }, default).AsTask());
        Assert.Contains("配置已变化", error.Message);
        Assert.Equal("gateway.invalid", Assert.Single(handler.Requests).RequestUri!.Host);
    }

    [Theory]
    [InlineData("chat", "")]
    [InlineData("chat", "data: {broken\n\ndata: [DONE]\n\n")]
    [InlineData("chat", "data: {\"choices\":[{\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n")]
    [InlineData("chat", "data: {\"error\":{\"message\":\"fail\"}}\n\ndata: [DONE]\n\n")]
    [InlineData("responses", "")]
    [InlineData("responses", "data: [DONE]\n\n")]
    [InlineData("responses", "data: {\"type\":\"response.failed\"}\n\n")]
    public async Task UnfinishedStreamNeverHandsToolsToHarness(string format, string ending)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var provider = OfflineProvider(format);
        var frame = format == "chat" ? HeadingsFrame : """
            data: {"type":"response.output_item.done","item":{"type":"function_call","call_id":"c","name":"submit_headings","arguments":"{\"lines\":[1]}"}}
            """;
        var handler = new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(frame + "\n\n" + ending)
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        await config.SaveConfigAsync(new([provider]), default);
        var client = new StandardChatCompletionClient(config, http);
        var calls = new List<ChatToolCall>();
        await Assert.ThrowsAsync<BridgeRequestException>(async () =>
        {
            await foreach (var item in client.StreamChatAsync(new(provider.Key, "writer", "", [new("user", "查询")],
                [new("submit_headings", "提交", default)], RequireToolCall: true), default))
                if (item.ToolCall is { } call) calls.Add(call);
        });
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("chat", "{}")]
    [InlineData("chat", "{broken")]
    [InlineData("chat", """{"error":{"message":"dummy"}}""")]
    [InlineData("chat", """{"choices":[{"message":{"content":""}}]}""")]
    [InlineData("responses", """{"status":"failed","output_text":"no"}""")]
    [InlineData("anthropic", """{"type":"error","error":{"message":"dummy"}}""")]
    [InlineData("interactions", """{"steps":[]}""")]
    [InlineData("gemini", """{"choices":[{"message":{"content":"wrong"}}]}""")]
    public async Task ConnectionChecksRequireAValidModelReply(string format, string response)
    {
        using var http = new HttpClient(new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = JsonContent(response) }));
        var service = new FileSystemLlmConfigurationService(CreateOptions(), http);
        var error = await Assert.ThrowsAsync<BridgeRequestException>(() => service.TestConnectionAsync(
            new("demo", "https://gateway.invalid", format, "", "dummy", "writer"), default).AsTask());
        Assert.DoesNotContain("dummy", error.Message);
    }

    [Theory]
    [InlineData("http://messages", "anthropic", "/v1/messages")]
    [InlineData("http://responses", "responses", "/responses")]
    [InlineData("https://gateway.invalid/team/models/chat/completions", "chat", "/team/models/chat/completions")]
    [InlineData("https://gateway.invalid/team/responses", "chat", "/team/responses/chat/completions")]
    [InlineData("https://gateway.invalid/team/models", "anthropic", "/team/models/messages")]
    public async Task GatewayPreviewSurvivesRepeatedSave(string address, string type, string path)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var service = new FileSystemLlmConfigurationService(options);
        var provider = OfflineProvider(type) with { BaseUrl = address };
        for (var i = 0; i < 3; i++)
        {
            var endpoint = LlmEndpoint.BuildEndpointUrl(provider.BaseUrl, type);
            Assert.Equal(new Uri(address).Authority, endpoint.Authority);
            Assert.Equal(path, endpoint.AbsolutePath);
            await service.SaveConfigAsync(new([provider]), default);
            provider = Assert.Single((await service.GetConfigAsync(default)).Providers, p => p.Key == provider.Key);
        }
    }

    [Fact]
    public async Task TextOnlyModelKeepsConversationWithoutReplayingToolData()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var p = OfflineProvider();
        var handler = new RecordingHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n")
        });
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        await config.SaveConfigAsync(new([p with { CustomModels = [p.CustomModels[0] with { SupportsTools = false }] }]), default);
        var client = new StandardChatCompletionClient(config, http);
        ChatCompletionMessage[] history = [new("user", "first"), new("assistant", "", ToolCalls: [new("c", "read", "{}")]),
            new("tool", "private-result", ToolCallId: "c"), new("assistant", "reply"), new("user", "next")];
        await client.StreamChatAsync(new(p.Key, "writer", "", history), default).ToListAsync();
        var body = Assert.Single(handler.RequestBodies);
        Assert.DoesNotContain("private-result", body);
        Assert.DoesNotContain("tool", body);
        Assert.Equal(["first", "reply", "next"], JsonElement.Parse(body).GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("content").GetString()));
        Assert.Equal("private-result", history[2].Content);
    }

    [Theory]
    [InlineData("ok", 2)]
    [InlineData("wrong-reply", 2)]
    [InlineData("no-tool", 1)]
    [InlineData("interrupted", 1)]
    public async Task ToolProbeRequiresTwoCompleteRoundsAndTheReturnedCode(string scenario, int expected)
    {
        var p = OfflineProvider();
        var count = 0;
        var handler = new RecordingHttpMessageHandler(request =>
        {
            count++;
            var body = JsonElement.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var messages = body.GetProperty("messages");
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.Equal("probe", Assert.Single(body.GetProperty("tools").EnumerateArray()).GetProperty("function").GetProperty("name").GetString());
            var frame = "";
            if (count == 1)
            {
                Assert.Single(messages.EnumerateArray());
                Assert.Equal("required", body.GetProperty("tool_choice").GetString());
                frame = scenario == "no-tool" ? """{"choices":[{"delta":{"content":"hi"}}]}""" :
                    """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c","function":{"name":"probe","arguments":"{\"value\":\"ok\"}"}}]}}]}""";
            }
            else
            {
                Assert.Equal("auto", body.GetProperty("tool_choice").GetString());
                Assert.Equal("c", messages[2].GetProperty("tool_call_id").GetString());
                var code = messages[2].GetProperty("content").GetString()!;
                Assert.DoesNotContain(code, messages[0].GetProperty("content").GetString());
                var answer = scenario == "wrong-reply" ? "incorrect" : code;
                frame = """{"choices":[{"delta":{"content":"ANSWER"}}]}""".Replace("ANSWER", answer);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + frame + "\n\n" +
                (scenario == "interrupted" ? "" : "data: [DONE]\n\n")) };
        });
        using var http = new HttpClient(handler);
        var service = new FileSystemLlmConfigurationService(CreateOptions(), http);
        Task Run() => service.TestToolsAsync(new(p.Key, p.BaseUrl, p.EndpointType, "", "dummy", "writer"), default).AsTask();
        if (scenario == "ok") await Run();
        else await Assert.ThrowsAsync<BridgeRequestException>(Run);
        Assert.Equal(expected, count);
        Assert.All(handler.Requests, r => Assert.Equal("https://gateway.invalid/team/chat/completions", r.RequestUri!.AbsoluteUri));
    }

    [Fact]
    public async Task ModelProfileKeepsTheExistingCheckpointKey()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var config = new FileSystemLlmConfigurationService(options);
        var model = new ModelInfoPayload("model-0001", "Model 1", 8192, 4096, true, ["low", "high"], false);
        var provider = OfflineProvider() with
        {
            Key = "test", BaseUrl = "https://offline.invalid/team", CustomModels = [model]
        };
        await config.SaveConfigAsync(new([provider]), default);
        var client = new StandardChatCompletionClient(config);
        var version = await client.CaptureAsync(provider.Key, model.Id, default);
        Assert.NotNull(version);
        // 固定切换到源生成序列化之前的公开摘要，避免字段名或顺序变化使已有进度失效。
        Assert.Equal("4BC03F46BA5C912035A9CE0393077ABB8D75E2261CB532F426D8CFA4F9074B82", version.Profile);
    }

    [Fact]
    public async Task ConfigReadsNoticeExternalChangesWithSameSizeAndTimestamp()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var writer = new FileSystemLlmConfigurationService(options);
        var reader = new FileSystemLlmConfigurationService(options);
        var client = new StandardChatCompletionClient(reader);
        var provider = OfflineProvider();
        await writer.SaveConfigAsync(new([provider]), default);
        var file = Path.Combine(options.DefaultDataDirectory, "llm", "config.enc");
        var time = File.GetLastWriteTimeUtc(file);
        var size = new FileInfo(file).Length;
        var original = await client.CaptureAsync(provider.Key, "writer", default);
        Assert.NotNull(original);
        var initialModels = await reader.GetModelsAsync(default);
        Assert.Equal("写作", Assert.Single(initialModels).ModelName);

        // 模拟另一进程用同长度的密钥保存，并保留原文件时间。
        await writer.SaveConfigAsync(new([provider with { ApiKey = "other" }]), default);
        File.SetLastWriteTimeUtc(file, time);
        Assert.Equal(size, new FileInfo(file).Length);
        var current = await client.CaptureAsync(provider.Key, "writer", default);
        Assert.NotNull(current);
        Assert.Equal(original.Profile, current.Profile);
        Assert.NotEqual(original.Credential, current.Credential);

        await writer.SaveConfigAsync(new([provider with
        {
            CustomModels = [provider.CustomModels[0] with { Name = "创作" }]
        }]), default);
        File.SetLastWriteTimeUtc(file, time);
        Assert.Equal(size, new FileInfo(file).Length);
        Assert.Equal("创作", Assert.Single(await reader.GetModelsAsync(default)).ModelName);
        Assert.Equal("写作", initialModels[0].ModelName);

        await File.WriteAllBytesAsync(file, []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetConfigAsync(default).AsTask());
        File.Delete(file);
        Assert.Empty(await reader.GetModelsAsync(default));
    }

    [Fact]
    public async Task ConfigViewProtectsModelCapabilitiesAndKeepsFirstOccurrence()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var service = new FileSystemLlmConfigurationService(options);
        var p = OfflineProvider();
        var model = p.CustomModels[0] with { SupportsThinking = true, ReasoningLevels = ["high"] };
        await service.SaveConfigAsync(new([p with
        {
            CustomModels = [model, model with { Id = " writer ", SupportsTools = false }, model with { Id = "Writer" }]
        }]), default);

        var view = await service.GetConfigAsync(default);
        var saved = view.Providers.Single(x => x.Key == p.Key);
        Assert.Equal(["writer", "Writer"], saved.CustomModels.Select(m => m.Id));
        Assert.True(saved.CustomModels[0].SupportsTools);
        AssertReadOnly(view.Providers);
        AssertReadOnly(saved.CustomModels);
        AssertReadOnly(view.Providers[0].BuiltinModels);
        AssertReadOnly(view.Providers[0].BuiltinModels[0].ReasoningLevels!);
        var available = await service.GetModelsAsync(default);
        AssertReadOnly(available);
        Assert.Same(available, await service.GetModelsAsync(default));
        AssertReadOnly(available[0].ReasoningLevels);
        Assert.All(available, item => Assert.Equal("high", Assert.Single(item.ReasoningLevels)));

        static void AssertReadOnly<T>(IReadOnlyList<T> items)
        {
            if (items is IList<T> list)
                Assert.Throws<NotSupportedException>(() => { list[0] = default!; });
        }
    }

    [Fact]
    public async Task ModelVersionSeparatesCacheIdentityFromCredentialAndRejectsChangesBeforeSending()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var p = OfflineProvider();
        var handler = new RecordingHttpMessageHandler(_ => throw new InvalidOperationException("Unexpected call"));
        using var http = new HttpClient(handler);
        var config = new FileSystemLlmConfigurationService(options, http);
        var client = new StandardChatCompletionClient(config, http);
        await config.SaveConfigAsync(new([p]), default);
        var original = await client.CaptureAsync(p.Key, "writer", default);
        Assert.NotNull(original);
        var request = new ChatCompletionRequest(p.Key, "writer", "", [new("user", "hi")]) { Version = original };
        foreach (var updated in new[]
        {
            p with { ApiKey = "another" }, p with { EndpointType = "responses" }, p with { Temperature = 0.6 },
            p with { BaseUrl = "https://alternate.invalid" },
            p with { CustomModels = [p.CustomModels[0] with { SupportsTools = false }] }
        })
        {
            await config.SaveConfigAsync(new([updated]), default);
            var current = await client.CaptureAsync(p.Key, "writer", default);
            Assert.NotNull(current);
            Assert.Equal(p.ApiKey != updated.ApiKey, current.Profile == original.Profile);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GenerateTextAsync(request, default).AsTask());
            Assert.Contains("配置已变化", error.Message);
        }
        Assert.Empty(handler.Requests);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AppInitializationOptions CreateOptions()
    {
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data")
        };
    }

    private static async ValueTask InitializeAsync(AppInitializationOptions options)
    {
        var initialization = new FileSystemAppInitializationService(options);
        await initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
    }

    private static StringContent JsonContent(string json)
    {
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private static JsonDocument ParseOutbound(BridgeDispatchResult result)
    {
        Assert.Null(result.CancelRequestId);
        Assert.False(string.IsNullOrWhiteSpace(result.OutboundJson));
        return JsonDocument.Parse(result.OutboundJson);
    }

    private static void AssertBridgeError(JsonElement root, string expectedId, string expectedCode)
    {
        Assert.Equal("response", root.GetProperty("kind").GetString());
        Assert.Equal(expectedId, root.GetProperty("id").GetString());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedCode, root.GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> RequestBodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }
}
