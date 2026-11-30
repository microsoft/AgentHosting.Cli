using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;
using Microsoft.CopilotStudio.Sync;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class WorkflowFlowRpValidationAdapterTests : IDisposable
{
    private const string EnvironmentId = "Default-11111111-2222-3333-4444-555555555555";
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string ObjectId = "ffffffff-ffff-ffff-ffff-ffffffffffff";
    private const string Source = """
        {"properties":{"connectionReferences":{},"definition":{
          "$schema":"https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#",
          "contentVersion":"1.0.0.0",
          "triggers":{"manual":{"type":"Request","kind":"Button","inputs":{"schema":{}},"metadata":{
            "associatedData":{"graph":{"nodes":[{"id":"guard","type":"ifElse"},{"id":"stop","type":"end"}],
              "edges":[{"source":"guard","target":"stop","sourceHandle":"else"}]},
              "nodeActionMapping":{"guard":["Guard"],"stop":["Stop"]}}}}},
          "actions":{"Record_Timestamp":{"type":"Compose","inputs":"@utcNow()","runAfter":{}}}
        }}}
        """;
    private readonly TemporaryWorkspace _workspace = new(withProjectFile: false);
    private readonly FakeWorkflowStorePort _store = new();
    private readonly Credentials _credentials = new();
    private readonly CheckerHandler _handler = new();

    public void Dispose()
    {
        _handler.Dispose();
        _workspace.Dispose();
    }

    private static CopilotEnvironmentContext Environment() => new()
    {
        EnvironmentId = EnvironmentId,
        TenantId = TenantId,
        DataverseOrganization = new Uri("https://target.crmtest.dynamics.com/"),
        Context = new(new AuthProfile
        {
            ProfileId = "selected",
            AccountKey = "selected-account",
            Username = "",
            TenantId = TenantId,
            ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
            Cloud = CloudInstance.Public,
            Ring = PowerPlatformApiRing.Test,
        }, PowerPlatformApiTargetConfig.Test),
    };

    private WorkflowFlowRpValidationAdapter Adapter() => new(
        _store, new WorkflowWorkspaceAdapter(), _credentials, () => _handler);

    private string Write(JsonObject? source = null)
    {
        WorkflowFixtures.Write(_workspace.Root, "Preflight", definition: source?.ToJsonString() ?? Source);
        return WorkflowWorkspaceFixtures.Single(_workspace.Root).DefinitionPath;
    }

    [Theory]
    [InlineData(PowerPlatformApiRing.Production, false, 30, "aa", "api.powerplatform.com")]
    [InlineData(PowerPlatformApiRing.Preprod, false, 31, "a", "api.preprod.powerplatform.com")]
    [InlineData(PowerPlatformApiRing.Test, true, 31, "a", "api.test.powerplatform.com")]
    public void EndpointUsesTheSelectedRingAndEnvironmentShard(PowerPlatformApiRing ring, bool isDefault,
        int prefixLength, string shard, string host)
    {
        var environment = (isDefault ? "Default-" : "") + "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var prefix = (isDefault ? "default" : "") + new string('a', prefixLength);

        var endpoint = WorkflowFlowRpValidationAdapter.Endpoint(environment,
            PowerPlatformApiTargetSelection.TargetFor(CloudInstance.Public, ring), "new");

        Assert.Equal(new Uri($"https://{prefix}.{shard}.environment.{host}/powerautomate/flows/new/checkFlowAlerts?agentValidations=true&api-version=2024-10-01"), endpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidatesTheLocalDefinitionWithoutSavingNewOrExistingFlows(bool exists)
    {
        var path = Write();
        var before = File.ReadAllText(path);
        var folder = WorkflowWorkspaceFixtures.Single(_workspace.Root);
        if (exists)
            _store.Cloud[folder.WorkflowId] = new WorkflowDocument
            {
                WorkflowId = folder.WorkflowId,
                Name = "Remote copy differs",
                State = WorkflowStateProjection.Draft,
            };
        var environment = Environment();

        await Adapter().ValidateAsync(environment, _workspace.Root, default);

        var call = Assert.Single(_handler.Calls);
        var flowId = exists ? folder.WorkflowId.ToString("D") : "new";
        Assert.Equal(WorkflowFlowRpValidationAdapter.Endpoint(EnvironmentId, PowerPlatformApiTargetConfig.Test, flowId), call.Uri);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("application/json", call.ContentType);
        var expected = JsonNode.Parse(Source)!["properties"]!["definition"];
        Assert.True(JsonNode.DeepEquals(expected, call.Body["properties"]!["definition"]));
        Assert.Equal("properties", Assert.Single(call.Body).Key);
        Assert.Equal("definition", Assert.Single(call.Body["properties"]!.AsObject()).Key);
        var auth = Assert.Single(_credentials.Requests);
        Assert.Same(environment.Context!.Profile, auth.Profile);
        Assert.Equal(TenantId, auth.Tenant);
        Assert.Equal(["https://api.bap.microsoft.com//.default"], auth.Scopes);
        Assert.Equal("Bearer " + _credentials.Token, call.Authorization);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal([$"read-local:{folder.WorkflowId}", $"get:{folder.WorkflowId}"], _store.Calls);
    }

    [Fact]
    public async Task BackendAcceptanceDoesNotClaimStudioGraphCompilation()
    {
        Write();

        var result = await Adapter().ValidateAsync(Environment(), _workspace.Root, default);

        Assert.Equal([WorkflowFlowRpValidationAdapter.GraphCompilationWarning], result.Warnings);
        var definition = Assert.Single(_handler.Calls).Body["properties"]!["definition"]!;
        Assert.Single(definition["actions"]!.AsObject());
        Assert.NotNull(definition["triggers"]!["manual"]!["metadata"]!["associatedData"]!["graph"]);
        Assert.NotNull(definition["triggers"]!["manual"]!["metadata"]!["associatedData"]!["nodeActionMapping"]);
    }

    [Fact]
    public async Task WarningsAreReturnedWithoutInventingAGraphVerdictForLeanDefinitions()
    {
        var source = JsonNode.Parse(Source)!.AsObject();
        source["properties"]!["definition"]!["triggers"]!["manual"]!.AsObject().Remove("metadata");
        Write(source);
        _handler.Response = """{"errors":[],"warnings":[{"errorDescription":"Review the selected connector.","fixInstructions":{"markdownText":"Instructions"}}]}""";

        var result = await Adapter().ValidateAsync(Environment(), _workspace.Root, default);

        Assert.Equal(["Review the selected connector."], result.Warnings);
    }

    [Fact]
    public async Task Http200WithTheObservedNestingErrorRejectsTheWorkflow()
    {
        Write();
        _handler.Response = """
            {"errors":[{"errorDescription":"Your flow definition failed publish-time validation. The template actions 'Condition_10' are nested at level '9' which exceeds the maximum nesting limit of '8'.",
            "fixInstructions":{"markdownText":"Update the flow definition."},"ruleId":"DefinitionValidation"}],"warnings":[]}
            """;

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationFailed, failure.ErrorCode);
        Assert.Equal(ExitCodes.Usage, failure.ExitCode);
        Assert.Contains("Condition_10", failure.Message);
        Assert.Contains("level '9'", failure.Message);
        Assert.Contains("limit of '8'", failure.Message);
        Assert.Empty(_store.Cloud);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"errors":[]}""")]
    [InlineData("""{"warnings":[]}""")]
    [InlineData("""{"errors":null,"warnings":[]}""")]
    [InlineData("""{"errors":[],"warnings":[{}]}""")]
    [InlineData("""{"errors":[null],"warnings":[]}""")]
    [InlineData("not-json")]
    public async Task MissingMalformedAndErrorOnlyEndpointResultsCannotPermitUpload(string response)
    {
        Write();
        _handler.Response = response;

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationUnavailable, failure.ErrorCode);
        Assert.Empty(_store.Cloud);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(302)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task HttpFailuresBlockWithoutLeakingOrReplayingTheResponse(int status)
    {
        Write();
        _handler.Status = (HttpStatusCode)status;
        _handler.Response = "private-response-body";

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationUnavailable, failure.ErrorCode);
        Assert.DoesNotContain("private-response-body", failure.ToString());
        Assert.Single(_handler.Calls);
        Assert.Empty(_store.Cloud);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesChangedDuringValidationCannotUseTheEarlierVerdict(bool metadata)
    {
        var path = Write();
        if (metadata)
            path = WorkflowWorkspaceFixtures.Single(_workspace.Root).MetadataPath;
        _handler.BeforeResponse = _ =>
        {
            File.AppendAllText(path, "\n ");
            return Task.CompletedTask;
        };

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationFailed, failure.ErrorCode);
        Assert.Contains("changed during validation", failure.Message);
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToUnavailableValidation()
    {
        Write();
        using var cancellation = new CancellationTokenSource();
        _handler.BeforeResponse = token =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, cancellation.Token));
    }

    [Fact]
    public async Task OversizedResponsesCannotPermitUpload()
    {
        Write();
        _handler.Response = new string('x', 1024 * 1024 + 1);

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationUnavailable, failure.ErrorCode);
        Assert.Empty(_store.Cloud);
    }

    [Fact]
    public async Task TransportTimeoutBlocksWithoutAValidityVerdict()
    {
        Write();
        _handler.BeforeResponse = _ => throw new TaskCanceledException();

        var failure = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Equal(ErrorCodes.Deployment.WorkflowValidationUnavailable, failure.ErrorCode);
    }

    [Theory]
    [InlineData("aud", "https://api.powerplatform.com")]
    [InlineData("appid", "04b07795-8ddb-461a-bbee-02f9e1bf7b46")]
    [InlineData("tid", "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("scp", "")]
    [InlineData("idtyp", "app")]
    public async Task WrongResourceApplicationTenantOrPrincipalFailsBeforeAnyWorkflowRequest(string claim, string value)
    {
        _credentials.Overrides[claim] = value;

        await Assert.ThrowsAsync<TokenClaimException>(() =>
            Adapter().ValidateAsync(Environment(), _workspace.Root, default));

        Assert.Empty(_handler.Calls);
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task DifferentResourcePrincipalCannotReuseTheCapturedOperation()
    {
        var environment = Environment();
        environment = environment with
        {
            ResourcePrincipal = new(environment.Context!, TenantId, "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee", null),
        };

        await Assert.ThrowsAsync<AuthenticationContextException>(() =>
            Adapter().ValidateAsync(environment, _workspace.Root, default));

        Assert.Empty(_handler.Calls);
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task UnsupportedCloudFailsBeforeAcquiringCredentialsOrOpeningTransport()
    {
        var environment = Environment() with
        {
            Context = new(new AuthProfile { AccountKey = "selected-account", Username = "", Cloud = CloudInstance.UsGov },
                PowerPlatformApiTargetSelection.TargetFor(CloudInstance.UsGov, PowerPlatformApiRing.Production)),
        };

        await Assert.ThrowsAsync<WorkflowValidationException>(() => Adapter().ValidateAsync(environment, _workspace.Root, default));

        Assert.Empty(_credentials.Requests);
        Assert.Empty(_handler.Calls);
    }

    private sealed class Credentials : IProfileCredentialProvider
    {
        internal List<(AuthProfile Profile, IReadOnlyList<string> Scopes, string? Tenant)> Requests { get; } = [];
        internal Dictionary<string, object> Overrides { get; } = [];
        internal string? Token { get; private set; }

        public Task<TokenAcquisitionResult> AcquireAsync(AuthProfile profile, IReadOnlyList<string> scopes,
            string? tenantId, CancellationToken cancellationToken)
        {
            Requests.Add((profile, scopes, tenantId));
            var claims = new Dictionary<string, object>
            {
                ["aud"] = "https://api.bap.microsoft.com",
                ["appid"] = PowerPlatformApiPermissions.AgentHostCliApplicationId,
                ["tid"] = TenantId,
                ["oid"] = ObjectId,
                ["scp"] = "user_impersonation",
                ["idtyp"] = "user",
            };
            foreach (var claim in Overrides)
                claims[claim.Key] = claim.Value;
            Token = ProfileCredentialTests.Jwt(claims);
            return Task.FromResult(new TokenAcquisitionResult
            {
                AccessToken = Token,
                TenantId = tenantId,
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
            });
        }

        public Task<AuthProfile> AuthenticateAsync(AuthCreateRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteCreationAsync(AuthProfile profile, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveOwnedCredentialAsync(AuthProfile profile, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed record Call(Uri? Uri, HttpMethod Method, string? Authorization, string? ContentType, JsonObject Body);

    private sealed class CheckerHandler : HttpMessageHandler
    {
        internal List<Call> Calls { get; } = [];
        internal string Response { get; set; } = """{"errors":[],"warnings":[]}""";
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal Func<CancellationToken, Task>? BeforeResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            Calls.Add(new(request.RequestUri, request.Method, request.Headers.Authorization?.ToString(),
                request.Content.Headers.ContentType?.MediaType, body));
            if (BeforeResponse is { } before)
                await before(cancellationToken);
            return new(Status) { Content = new StringContent(Response, Encoding.UTF8, "application/json") };
        }
    }
}
