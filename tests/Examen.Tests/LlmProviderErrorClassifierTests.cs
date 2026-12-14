using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Examen.Agents.Native;
using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Examen.Infrastructure.Security;
using Microsoft.Extensions.AI;

namespace Examen.Tests;

/// <summary>
/// ADR-017 Decision 2: deterministic provider auth/config errors become <see cref="AgentStopReason.ConfigurationError"/>;
/// transient and prompt-dependent errors stay <see cref="AgentStopReason.Failed"/>.
/// </summary>
public sealed class LlmProviderErrorClassifierTests : IDisposable
{
    private const string LeakedSecret = "leaked-secret-value";

    private readonly string _workspaceRoot;

    public LlmProviderErrorClassifierTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"examen-adr017-classifier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    // Decision 2
    [Theory]
    [InlineData("llm-configuration")]
    [InlineData("authentication-failed")]
    [InlineData("credential-unavailable")]
    [InlineData("client-result-401")]
    [InlineData("client-result-403")]
    [InlineData("client-result-404")]
    [InlineData("request-failed-401")]
    [InlineData("request-failed-403")]
    [InlineData("request-failed-404")]
    [InlineData("http-401")]
    [InlineData("http-403")]
    [InlineData("http-404")]
    [InlineData("client-result-400-aadsts-in-message")]
    [InlineData("client-result-400-tenant-in-raw-content")]
    [InlineData("client-result-400-deployment-in-raw-content")]
    [InlineData("request-failed-400-deployment-not-found")]
    [InlineData("http-400-unsupported-api-version")]
    [InlineData("inner-client-result-401")]
    [InlineData("inner-authentication-failed")]
    [InlineData("aggregate-request-failed-400-aadsts")]
    [InlineData("aggregate-nested-inner-credential-unavailable")]
    public void Classify_DeterministicAuthOrConfigurationErrors_ReturnConfigurationError(string scenario)
    {
        var exception = CreateException(scenario);

        Assert.Equal(AgentStopReason.ConfigurationError, LlmProviderErrorClassifier.Classify(exception));
        Assert.True(LlmProviderErrorClassifier.TryFindConfigurationError(exception, out var cause));
        Assert.NotNull(cause);
    }

    // Decision 2: every ADR marker, matched case-insensitively.
    [Theory]
    [InlineData("AADSTS50020: user account from identity provider does not exist")]
    [InlineData("Token TENANT mismatch")]
    [InlineData("authenticationtypedisabled: key auth disabled")]
    [InlineData("InvalidAuthenticationToken")]
    [InlineData("code: INVALID_API_KEY")]
    [InlineData("DeploymentNotFound")]
    [InlineData("model_not_found")]
    [InlineData("unsupported_api_version")]
    [InlineData("missing API-VERSION query parameter")]
    [InlineData("SubscriptionNotFound")]
    [InlineData("AccountNotFound")]
    public void Classify_BadRequestWithConfigurationMarker_ReturnsConfigurationError(string message)
    {
        var exception = new HttpRequestException(message, inner: null, HttpStatusCode.BadRequest);

        Assert.Equal(AgentStopReason.ConfigurationError, LlmProviderErrorClassifier.Classify(exception));
    }

    // Decision 2
    [Theory]
    [InlineData("client-result-429")]
    [InlineData("request-failed-429")]
    [InlineData("http-429")]
    [InlineData("client-result-500")]
    [InlineData("client-result-502")]
    [InlineData("client-result-503")]
    [InlineData("request-failed-500")]
    [InlineData("http-503")]
    [InlineData("client-result-400-generic")]
    [InlineData("request-failed-400-generic")]
    [InlineData("http-400-generic")]
    [InlineData("client-result-400-context-length-exceeded")]
    [InlineData("client-result-400-content-filter-in-raw-content")]
    [InlineData("client-result-400-context-length-exceeded-mentioning-api-version")]
    [InlineData("client-result-without-response")]
    [InlineData("http-without-status")]
    [InlineData("malformed-tool-call")]
    [InlineData("json-exception")]
    [InlineData("aggregate-transient-only")]
    public void Classify_TransientOrPromptDependentErrors_RemainFailed(string scenario)
    {
        var exception = CreateException(scenario);

        Assert.Equal(AgentStopReason.Failed, LlmProviderErrorClassifier.Classify(exception));
        Assert.False(LlmProviderErrorClassifier.TryFindConfigurationError(exception, out var cause));
        Assert.Same(exception, cause);
    }

    // Decision 2
    [Fact]
    public async Task NativeLlmCodingAgent_ChatClientThrowsAuthError_ReturnsConfigurationError_WithRedactedMessage()
    {
        var exception = new ClientResultException(
            $"HTTP 401 (Unauthorized) Authorization: Bearer {LeakedSecret} api-key: {LeakedSecret}",
            new FakePipelineResponse(401, "{}"));
        var agent = new NativeLlmCodingAgent(new ThrowingChatClient(exception), new SafePathGuard(_workspaceRoot));

        var result = await agent.ExecuteAsync(new AgentExecutionRequest(CreateImplementingWorkItem("WI-1701"), AttemptNumber: 1));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentStopReason.ConfigurationError, result.StopReason);
        Assert.Contains("provider configuration error", result.ErrorMessage);
        Assert.DoesNotContain(LeakedSecret, result.ErrorMessage);
        Assert.DoesNotContain(LeakedSecret, result.Summary);
    }

    // Decision 2
    [Fact]
    public async Task NativeLlmCodingAgent_ChatClientThrowsTransientError_StillReturnsFailed()
    {
        var exception = new ClientResultException("HTTP 503 (Service Unavailable)", new FakePipelineResponse(503, "{}"));
        var agent = new NativeLlmCodingAgent(new ThrowingChatClient(exception), new SafePathGuard(_workspaceRoot));

        var result = await agent.ExecuteAsync(new AgentExecutionRequest(CreateImplementingWorkItem("WI-1702"), AttemptNumber: 1));

        Assert.Equal(AgentStopReason.Failed, result.StopReason);
    }

    // Decision 2
    [Fact]
    public async Task NativeReviewAgent_ChatClientThrowsWrappedAuthError_ReturnsConfigurationError()
    {
        var exception = new AggregateException(
            new AuthenticationFailedException($"DefaultAzureCredential failed: AADSTS700016 Bearer {LeakedSecret}"));
        var agent = new NativeReviewAgent(new ThrowingChatClient(exception), new SafePathGuard(_workspaceRoot));

        var result = await agent.ReviewAsync(new ReviewRequest(CreateImplementingWorkItem("WI-1703"), 1, CreateCompleteEvidence()));

        Assert.False(result.Succeeded);
        Assert.False(result.IsApproved);
        Assert.Equal(AgentStopReason.ConfigurationError, result.StopReason);
        Assert.Contains("AADSTS700016", result.ErrorMessage);
        Assert.DoesNotContain(LeakedSecret, result.ErrorMessage);
    }

    // Decision 2
    [Fact]
    public async Task NativeReviewAgent_ChatClientThrowsRateLimit_StillReturnsFailed()
    {
        var exception = new RequestFailedException(429, "Too Many Requests");
        var agent = new NativeReviewAgent(new ThrowingChatClient(exception), new SafePathGuard(_workspaceRoot));

        var result = await agent.ReviewAsync(new ReviewRequest(CreateImplementingWorkItem("WI-1704"), 1, CreateCompleteEvidence()));

        Assert.Equal(AgentStopReason.Failed, result.StopReason);
    }

    // Decision 2: a malformed JSON verdict is a model-output problem, never a configuration error.
    [Theory]
    [InlineData("not json at all")]
    [InlineData("{ \"summary\": \"tenant DeploymentNotFound\" ")]
    public async Task NativeReviewAgent_MalformedJsonVerdict_RemainsFailed(string payload)
    {
        var agent = new NativeReviewAgent(new FixedResponseChatClient(payload), new SafePathGuard(_workspaceRoot));

        var result = await agent.ReviewAsync(new ReviewRequest(CreateImplementingWorkItem("WI-1705"), 1, CreateCompleteEvidence()));

        Assert.Equal(AgentStopReason.Failed, result.StopReason);
    }

    // Decision 1, 4
    [Theory]
    [InlineData("https://ops:leaked-secret-value@example.openai.azure.com/?sig=leaked-secret-value#frag", "https://example.openai.azure.com/")]
    [InlineData("https://example.openai.azure.com:8443/proxy/v1?api-key=leaked-secret-value", "https://example.openai.azure.com:8443/proxy/v1")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1")]
    [InlineData("  https://api.openai.com/v1/  ", "https://api.openai.com/v1/")]
    public void SanitizeEndpoint_StripsUserInfoQueryAndFragment(string endpoint, string expected)
    {
        Assert.Equal(expected, ProviderDiagnosticsSanitizer.SanitizeEndpoint(endpoint));
    }

    // Decision 1
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a uri")]
    [InlineData("/relative/path")]
    public void SanitizeEndpoint_ReturnsNull_WhenEndpointCannotBeProvenSafe(string? endpoint)
    {
        Assert.Null(ProviderDiagnosticsSanitizer.SanitizeEndpoint(endpoint));
    }

    // Decision 4
    [Theory]
    [InlineData("Authorization: Bearer leaked-secret-value")]
    [InlineData("Authorization: bearer leaked-secret-value.part2")]
    [InlineData("api-key: leaked-secret-value")]
    [InlineData("api_key=leaked-secret-value")]
    [InlineData("{\"apiKey\": \"leaked-secret-value\"}")]
    [InlineData("POST https://ops:leaked-secret-value@example.openai.azure.com/openai/deployments/d/chat?api-key=leaked-secret-value failed")]
    [InlineData("Incorrect key provided: sk-leaked-secret-value-0123456789")]
    public void RedactSecrets_RemovesBearerTokensApiKeysAndUrlCredentials(string raw)
    {
        var redacted = ProviderDiagnosticsSanitizer.RedactSecrets(raw);

        Assert.DoesNotContain(LeakedSecret, redacted);
    }

    // Decision 4
    [Fact]
    public void RedactSecrets_KeepsSanitizedUrlForDiagnostics()
    {
        var redacted = ProviderDiagnosticsSanitizer.RedactSecrets(
            "POST https://ops:pw@example.openai.azure.com/openai/deployments/d/chat?api-version=2024-10-21 returned 404");

        Assert.Equal("POST https://example.openai.azure.com/openai/deployments/d/chat returned 404", redacted);
    }

    // Decision 1, 4
    [Fact]
    public void ProviderConfigurationException_Message_IsActionableAndSecretSafe()
    {
        var exception = new ProviderConfigurationException(
            role: "coding",
            provider: "azure-openai",
            model: "gpt-5-mini",
            endpoint: $"https://ops:{LeakedSecret}@example.openai.azure.com/?sig={LeakedSecret}",
            cause: $"HTTP 400 AADSTS50020 tenant mismatch. Authorization: Bearer {LeakedSecret}");

        Assert.Equal("coding", exception.Role);
        Assert.Equal("azure-openai", exception.Provider);
        Assert.Equal("gpt-5-mini", exception.Model);
        Assert.Equal("https://example.openai.azure.com/", exception.Endpoint);
        Assert.Contains("role 'coding'", exception.Message);
        Assert.Contains("provider='azure-openai'", exception.Message);
        Assert.Contains("model='gpt-5-mini'", exception.Message);
        Assert.Contains("endpoint='https://example.openai.azure.com/'", exception.Message);
        Assert.Contains("AADSTS50020", exception.Message);
        Assert.Contains("FailedAttemptCount were preserved", exception.Message);
        Assert.DoesNotContain(LeakedSecret, exception.Message);
    }

    private static Exception CreateException(string scenario) => scenario switch
    {
        "llm-configuration" => new LlmConfigurationException("Missing EXAMEN_LLM_MODEL."),
        "authentication-failed" => new AuthenticationFailedException("DefaultAzureCredential failed to retrieve a token."),
        "credential-unavailable" => new CredentialUnavailableException("Azure CLI not logged in."),
        "client-result-401" => ClientResult(401, "HTTP 401 (Unauthorized)"),
        "client-result-403" => ClientResult(403, "HTTP 403 (Forbidden)"),
        "client-result-404" => ClientResult(404, "HTTP 404 (Not Found)"),
        "request-failed-401" => new RequestFailedException(401, "Unauthorized"),
        "request-failed-403" => new RequestFailedException(403, "Forbidden: missing RBAC role assignment"),
        "request-failed-404" => new RequestFailedException(404, "Resource not found"),
        "http-401" => Http(HttpStatusCode.Unauthorized, "Unauthorized"),
        "http-403" => Http(HttpStatusCode.Forbidden, "Forbidden"),
        "http-404" => Http(HttpStatusCode.NotFound, "Not Found"),
        "client-result-400-aadsts-in-message" => ClientResult(400, "HTTP 400 AADSTS50020: token from the wrong issuer"),
        "client-result-400-tenant-in-raw-content" => ClientResult(
            400,
            "HTTP 400 (Bad Request)",
            """{"error":{"code":"InvalidRequest","message":"Token tenant does not match resource tenant."}}"""),
        "client-result-400-deployment-in-raw-content" => ClientResult(
            400,
            "HTTP 400 (Bad Request)",
            """{"error":{"code":"DeploymentNotFound"}}"""),
        "request-failed-400-deployment-not-found" => new RequestFailedException(400, "DeploymentNotFound: deployment 'gpt-x' does not exist"),
        "http-400-unsupported-api-version" => Http(HttpStatusCode.BadRequest, "unsupported_api_version"),
        "inner-client-result-401" => new InvalidOperationException("Agent run failed.", ClientResult(401, "HTTP 401")),
        "inner-authentication-failed" => new HttpRequestException("Send failed.", new AuthenticationFailedException("token")),
        "aggregate-request-failed-400-aadsts" => new AggregateException(
            new TimeoutException("unrelated"),
            new RequestFailedException(400, "AADSTS700016: application not found in tenant")),
        "aggregate-nested-inner-credential-unavailable" => new AggregateException(
            new InvalidOperationException("outer", new CredentialUnavailableException("no credential"))),
        "client-result-429" => ClientResult(429, "HTTP 429 (Too Many Requests) tenant quota"),
        "request-failed-429" => new RequestFailedException(429, "Rate limit exceeded"),
        "http-429" => Http(HttpStatusCode.TooManyRequests, "Too Many Requests"),
        "client-result-500" => ClientResult(500, "HTTP 500 (Internal Server Error)"),
        "client-result-502" => ClientResult(502, "HTTP 502 (Bad Gateway)"),
        "client-result-503" => ClientResult(503, "HTTP 503 (Service Unavailable) AADSTS-like text"),
        "request-failed-500" => new RequestFailedException(500, "Internal error"),
        "http-503" => Http(HttpStatusCode.ServiceUnavailable, "Service Unavailable"),
        "client-result-400-generic" => ClientResult(400, "HTTP 400 Invalid value for 'temperature'."),
        "request-failed-400-generic" => new RequestFailedException(400, "Invalid request body"),
        "http-400-generic" => Http(HttpStatusCode.BadRequest, "Bad Request"),
        "client-result-400-context-length-exceeded" => ClientResult(400, "HTTP 400 (invalid_request_error: context_length_exceeded)"),
        "client-result-400-content-filter-in-raw-content" => ClientResult(
            400,
            "HTTP 400 (Bad Request)",
            """{"error":{"code":"content_filter","message":"The response was filtered."}}"""),
        "client-result-400-context-length-exceeded-mentioning-api-version" => ClientResult(
            400,
            "HTTP 400 context_length_exceeded for api-version 2024-10-21"),
        "client-result-without-response" => new ClientResultException("Connection reset", response: null),
        "http-without-status" => new HttpRequestException("No such host is known."),
        "malformed-tool-call" => ClientResult(400, "HTTP 400 Invalid 'messages[3].tool_calls': malformed arguments."),
        "json-exception" => new JsonException("'}' is invalid after a value."),
        "aggregate-transient-only" => new AggregateException(
            ClientResult(429, "HTTP 429"),
            new RequestFailedException(500, "Internal error")),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario.")
    };

    private static ClientResultException ClientResult(int status, string message, string content = "{}") =>
        new(message, new FakePipelineResponse(status, content));

    private static HttpRequestException Http(HttpStatusCode statusCode, string message) =>
        new(message, inner: null, statusCode);

    private static WorkItemContext CreateImplementingWorkItem(string id)
    {
        var item = WorkItemContext.Create(id, $"ADR-017 {id}");
        item.SubmitForSpecApproval("docs/specs/sample.md", "docs/adr/017.md");
        item.ApproveSpec();
        return item;
    }

    private static AcceptanceEvidence CreateCompleteEvidence() =>
        new(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Deterministic verification succeeded.",
            ExecutionOutput: "[build] SUCCEEDED; [test] SUCCEEDED",
            CollectedAtUtc: DateTimeOffset.UtcNow);

    private sealed class FakePipelineResponse(int status, string content) : PipelineResponse
    {
        private readonly BinaryData _content = BinaryData.FromString(content);

        public override int Status => status;

        public override string ReasonPhrase => string.Empty;

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => _content;

        protected override PipelineResponseHeaders HeadersCore => throw new NotSupportedException();

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => _content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_content);

        public override void Dispose()
        {
        }
    }

    private sealed class ThrowingChatClient(Exception exception) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(exception);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FixedResponseChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
