using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Factory.Core.Domain;
using Factory.Infrastructure.Persistence;
using Factory.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Factory.Tests;

public enum ElicitationSupport
{
    Form,
    UrlOnly,
    None
}

internal sealed record HitlClientProfile(
    string ProtocolVersion,
    ElicitationSupport Support,
    Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? Answer = null,
    string? HitlMode = null);

internal static class McpProtocolEras
{
    public const string Legacy = "2025-11-25";
    public const string Mrtr = "2026-07-28";
}

// Simulated host answers. Each one is what a human (or a host without a human) could send back for the form.
internal static class HitlAnswers
{
    public static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Approve(string actor) =>
        (_, _) => ValueTask.FromResult(Accepted("approve", actor));

    public static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Decline() =>
        (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" });

    public static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Cancel() =>
        (_, _) => ValueTask.FromResult(new ElicitResult { Action = "cancel" });

    public static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Deny(string actor) =>
        (_, _) => ValueTask.FromResult(Accepted("deny", actor));

    public static ElicitResult Accepted(string decision, string actor) => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement>
        {
            ["decision"] = JsonSerializer.SerializeToElement(decision),
            ["actor"] = JsonSerializer.SerializeToElement(actor)
        }
    };
}

// Copies every byte the server sends to the client, so a test can prove that no elicitation (legacy
// 'elicitation/create' or MRTR 'inputRequests') ever went over the wire, independent of the client's own handlers.
internal sealed class RecordingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly StringBuilder _recorded = new();
    private readonly Lock _gate = new();

    public RecordingReadStream(Stream inner)
    {
        _inner = inner;
    }

    public string RecordedText
    {
        get
        {
            lock (_gate)
            {
                return _recorded.ToString();
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Record(buffer.AsSpan(offset, read));
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken);
        Record(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
        // Read-only stream: nothing to flush.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Record(ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            _recorded.Append(Encoding.UTF8.GetString(bytes));
        }
    }
}

internal sealed class HitlRpcSession : IAsyncDisposable
{
    private readonly Pipe _clientToServer;
    private readonly Pipe _serverToClient;
    private readonly IHost _host;
    private readonly ConcurrentQueue<ElicitRequestParams> _elicitations;
    private readonly SemaphoreSlim _toolCallsCompleted;

    private HitlRpcSession(
        Pipe clientToServer,
        Pipe serverToClient,
        IHost host,
        McpClient client,
        RecordingReadStream serverTraffic,
        ConcurrentQueue<ElicitRequestParams> elicitations,
        SemaphoreSlim toolCallsCompleted,
        ConcurrentQueue<string> serverToolOutcomes)
    {
        ServerToolOutcomes = serverToolOutcomes;
        _clientToServer = clientToServer;
        _serverToClient = serverToClient;
        _host = host;
        Client = client;
        ServerTraffic = serverTraffic;
        _elicitations = elicitations;
        _toolCallsCompleted = toolCallsCompleted;
    }

    public McpClient Client { get; }

    public RecordingReadStream ServerTraffic { get; }

    public IReadOnlyCollection<ElicitRequestParams> Elicitations => _elicitations;

    // What each finished tools/call produced on the server: "success", the tool's error text, or "exception: <type>: <message>".
    public IReadOnlyCollection<string> ServerToolOutcomes { get; }

    // Legacy era: a server-to-client JSON-RPC request whose method is elicitation/create.
    public bool SawLegacyElicitation => ServerFrames().Any(static frame =>
        frame["method"]?.GetValueKind() == JsonValueKind.String
        && frame["method"]!.GetValue<string>() == RequestMethods.ElicitationCreate);

    // MRTR era: a response whose result carries inputRequests (an input-required result).
    public bool SawMrtrInputRequest => ServerFrames().Any(static frame =>
        frame["result"] is System.Text.Json.Nodes.JsonObject result && result.ContainsKey("inputRequests"));

    public static async Task<HitlRpcSession> StartAsync(HitlClientProfile profile, Func<string, string?>? environment = null)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var elicitations = new ConcurrentQueue<ElicitRequestParams>();
        var toolCallsCompleted = new SemaphoreSlim(0);
        var serverOutcomes = new ConcurrentQueue<string>();

        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Logging.ClearProviders();
        FactoryMcpHostBuilder
            .AddFactoryMcpServices(
                builder.Services,
                environment ?? (name => name == FactoryMcpHitlOptions.EnvironmentVariable ? profile.HitlMode : null))
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                try
                {
                    var result = await next(context, cancellationToken);
                    serverOutcomes.Enqueue(result.IsError == true
                        ? result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "error"
                        : "success");
                    return result;
                }
                catch (Exception ex)
                {
                    serverOutcomes.Enqueue($"exception: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }
                finally
                {
                    toolCallsCompleted.Release();
                }
            }));

        var host = builder.Build();
        await host.StartAsync();

        var serverTraffic = new RecordingReadStream(serverToClient.Reader.AsStream());
        var transport = new StreamClientTransport(
            serverInput: clientToServer.Writer.AsStream(),
            serverOutput: serverTraffic);
        var client = await McpClient.CreateAsync(transport, CreateClientOptions(profile, elicitations));
        return new HitlRpcSession(clientToServer, serverToClient, host, client, serverTraffic, elicitations, toolCallsCompleted, serverOutcomes);
    }

    private IEnumerable<System.Text.Json.Nodes.JsonObject> ServerFrames() =>
        ServerTraffic.RecordedText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => System.Text.Json.Nodes.JsonNode.Parse(line))
            .OfType<System.Text.Json.Nodes.JsonObject>();

    // Server-side completion signal from a call-tool filter: lets cancellation tests assert after the tool
    // handler really finished, without any wall-clock wait.
    public Task WaitForServerToolCallToFinishAsync() => _toolCallsCompleted.WaitAsync();

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _clientToServer.Writer.CompleteAsync();
        await _serverToClient.Writer.CompleteAsync();
        await _host.StopAsync();
        _host.Dispose();
        _toolCallsCompleted.Dispose();
    }

    private static McpClientOptions CreateClientOptions(
        HitlClientProfile profile,
        ConcurrentQueue<ElicitRequestParams> elicitations)
    {
        var options = new McpClientOptions { ProtocolVersion = profile.ProtocolVersion };
        if (profile.Support == ElicitationSupport.None)
        {
            return options;
        }

        if (profile.Support == ElicitationSupport.UrlOnly)
        {
            options.Capabilities = new ClientCapabilities
            {
                Elicitation = new ElicitationCapability { Url = new UrlElicitationCapability() }
            };
        }

        var answer = profile.Answer ?? HitlAnswers.Decline();
        options.Handlers = new McpClientHandlers
        {
            ElicitationHandler = (request, cancellationToken) =>
            {
                elicitations.Enqueue(request!);
                return answer(request!, cancellationToken);
            }
        };
        return options;
    }
}

internal sealed class HitlWorkItemSeeder
{
    public HitlWorkItemSeeder(string stateDir)
    {
        StateDir = stateDir;
        Store = new JsonFileWorkItemStore(Path.Combine(stateDir, "work-items"));
    }

    public string StateDir { get; }

    public JsonFileWorkItemStore Store { get; }

    public string LogsDirectory => Path.Combine(StateDir, "logs");

    public string WorkItemFile(string id) => Path.Combine(StateDir, "work-items", $"{id}.json");

    public async Task<WorkItemContext> SeedAwaitingSpecApprovalAsync(string id)
    {
        var item = WorkItemContext.Create(id, $"HITL item {id}");
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md", "mcp:seed");
        await Store.SaveAsync(item);
        return item;
    }

    // One failed attempt before passing verification, so FailedAttemptCount is non-zero and a reset would be visible.
    public async Task<WorkItemContext> SeedAwaitingAcceptanceAsync(string id, WorkspaceIsolationInfo? isolation = null)
    {
        var item = WorkItemContext.Create(id, $"HITL item {id}");
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md", "mcp:seed");
        item.ApproveSpec("mcp:seed");
        item.BeginVerification("seed");
        item.RecordVerificationFailure("first attempt failed", "seed");
        item.BeginVerification("seed");
        item.RecordVerificationSuccess(
            new AcceptanceEvidence(true, true, "1 file changed", "build and tests passed", DateTimeOffset.UnixEpoch),
            "seed");
        if (isolation is not null)
        {
            item.AttachWorkspaceIsolation(isolation);
        }

        await Store.SaveAsync(item);
        return item;
    }

    public async Task<WorkItemContext> SeedEscalatedAsync(string id)
    {
        var item = WorkItemContext.Create(id, $"HITL item {id}", maxAttempts: 1);
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md", "mcp:seed");
        item.ApproveSpec("mcp:seed");
        item.BeginVerification("seed");
        item.RecordVerificationFailure("ceiling reached", "seed");
        await Store.SaveAsync(item);
        return item;
    }

    public async Task<WorkItemContext> LoadAsync(string id) =>
        (await Store.LoadAsync(id)) ?? throw new InvalidOperationException($"Seeded work item '{id}' disappeared.");

    public bool AnySmokeLogWritten() =>
        Directory.Exists(LogsDirectory) && Directory.EnumerateFiles(LogsDirectory, "*", SearchOption.AllDirectories).Any();
}

// A JSON-RPC peer with no SDK client logic: it sends exactly the frames a test writes (including forged MRTR
// retries) and never answers an elicitation, so nothing on the client side can repair or replace forged input.
internal sealed class RawJsonRpcPeer : IAsyncDisposable
{
    private readonly Pipe _clientToServer;
    private readonly Pipe _serverToClient;
    private readonly IHost _host;
    private readonly StreamReader _reader;
    private readonly Stream _writer;
    private int _nextId;

    private RawJsonRpcPeer(Pipe clientToServer, Pipe serverToClient, IHost host)
    {
        _clientToServer = clientToServer;
        _serverToClient = serverToClient;
        _host = host;
        _reader = new StreamReader(serverToClient.Reader.AsStream(), Encoding.UTF8);
        _writer = clientToServer.Writer.AsStream();
    }

    public static async Task<RawJsonRpcPeer> StartAsync()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Logging.ClearProviders();
        FactoryMcpHostBuilder
            .AddFactoryMcpServices(builder.Services, static _ => null)
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream());

        var host = builder.Build();
        await host.StartAsync();
        return new RawJsonRpcPeer(clientToServer, serverToClient, host);
    }

    // 2026-07-28 has no initialize handshake: protocol version and capabilities travel in each request's _meta.
    public async Task<System.Text.Json.Nodes.JsonObject> CallToolAsync(
        string toolName,
        System.Text.Json.Nodes.JsonObject arguments,
        System.Text.Json.Nodes.JsonObject? inputResponses = null,
        string? requestState = null,
        System.Text.Json.Nodes.JsonObject? clientCapabilities = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var parameters = new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments,
            ["_meta"] = new System.Text.Json.Nodes.JsonObject
            {
                [MetaKeys.ProtocolVersion] = McpProtocolEras.Mrtr,
                [MetaKeys.ClientInfo] = new System.Text.Json.Nodes.JsonObject { ["name"] = "raw-peer", ["version"] = "1.0.0" },
                [MetaKeys.ClientCapabilities] = clientCapabilities ?? new System.Text.Json.Nodes.JsonObject
                {
                    ["elicitation"] = new System.Text.Json.Nodes.JsonObject { ["form"] = new System.Text.Json.Nodes.JsonObject() }
                }
            }
        };
        if (inputResponses is not null)
        {
            parameters["inputResponses"] = inputResponses;
        }

        if (requestState is not null)
        {
            parameters["requestState"] = requestState;
        }

        await SendRequestAsync(id, "tools/call", parameters);
        return await ReadResponseAsync(id, answerServerRequest: null);
    }

    // 2025-11-25 handshake with the capabilities object exactly as given, so the test controls the raw JSON the
    // server parses instead of whatever the SDK client would serialize.
    public async Task InitializeLegacyAsync(System.Text.Json.Nodes.JsonObject rawCapabilities)
    {
        var id = Interlocked.Increment(ref _nextId);
        await SendRequestAsync(id, "initialize", new System.Text.Json.Nodes.JsonObject
        {
            ["protocolVersion"] = McpProtocolEras.Legacy,
            ["capabilities"] = rawCapabilities,
            ["clientInfo"] = new System.Text.Json.Nodes.JsonObject { ["name"] = "raw-peer", ["version"] = "1.0.0" }
        });
        await ReadResponseAsync(id, answerServerRequest: null);
        await WriteFrameAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized"
        });
    }

    // Legacy tools/call: every elicitation/create the server sends meanwhile is answered with the given raw result.
    public async Task<System.Text.Json.Nodes.JsonObject> CallToolLegacyAsync(
        string toolName,
        System.Text.Json.Nodes.JsonObject arguments,
        System.Text.Json.Nodes.JsonObject rawElicitResult)
    {
        var id = Interlocked.Increment(ref _nextId);
        await SendRequestAsync(id, "tools/call", new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments
        });
        return await ReadResponseAsync(id, method => method == RequestMethods.ElicitationCreate ? rawElicitResult.DeepClone() : null);
    }

    private Task SendRequestAsync(int id, string method, System.Text.Json.Nodes.JsonObject parameters) =>
        WriteFrameAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        });

    private async Task WriteFrameAsync(System.Text.Json.Nodes.JsonObject frame)
    {
        await _writer.WriteAsync(Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n"));
        await _writer.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _clientToServer.Writer.CompleteAsync();
        await _serverToClient.Writer.CompleteAsync();
        await _host.StopAsync();
        _host.Dispose();
        _reader.Dispose();
    }

    // Server-to-client requests carry their own ids (which may collide with ours), so a frame with a 'method' is
    // never taken as the answer to one of our requests.
    private async Task<System.Text.Json.Nodes.JsonObject> ReadResponseAsync(
        int id,
        Func<string, System.Text.Json.Nodes.JsonNode?>? answerServerRequest)
    {
        while (await _reader.ReadLineAsync() is { } line)
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(line) is not System.Text.Json.Nodes.JsonObject message)
            {
                continue;
            }

            if (message["method"]?.GetValue<string>() is { } method)
            {
                await AnswerServerRequestAsync(message, method, answerServerRequest);
                continue;
            }

            if (message["id"]?.GetValueKind() == JsonValueKind.Number && message["id"]!.GetValue<int>() == id)
            {
                return message;
            }
        }

        throw new InvalidOperationException($"Server closed the stream before answering request {id}.");
    }

    private async Task AnswerServerRequestAsync(
        System.Text.Json.Nodes.JsonObject message,
        string method,
        Func<string, System.Text.Json.Nodes.JsonNode?>? answerServerRequest)
    {
        if (message["id"] is null || answerServerRequest?.Invoke(method) is not { } result)
        {
            return;
        }

        await WriteFrameAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = message["id"]!.DeepClone(),
            ["result"] = result
        });
    }
}
