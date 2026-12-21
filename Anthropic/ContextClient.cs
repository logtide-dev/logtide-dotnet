using Anthropic;
using Anthropic.Core;
using Anthropic.Services;
using LogTide.SDK.AI;

namespace LogTide.SDK.Anthropic;

/// <summary>
/// The recorded client, whose message services keep the context of the application's calls. Written out
/// because a generated proxy cannot implement <c>init</c> accessors.
/// </summary>
internal sealed class ContextClient(IAnthropicClient inner, AiContext? made) : IAnthropicClient
{
    public HttpClient HttpClient { get => inner.HttpClient; init => throw Fixed(); }
    public IReadOnlyList<DelegatingHandler> Handlers { get => inner.Handlers; init => throw Fixed(); }
    public string BaseUrl { get => inner.BaseUrl; init => throw Fixed(); }
    public bool ResponseValidation { get => inner.ResponseValidation; init => throw Fixed(); }
    public int? MaxRetries { get => inner.MaxRetries; init => throw Fixed(); }
    public TimeSpan? Timeout { get => inner.Timeout; init => throw Fixed(); }
    public TimeSpan? StreamIdleTimeout { get => inner.StreamIdleTimeout; init => throw Fixed(); }
    public OpenTelemetryOptions? OpenTelemetry { get => inner.OpenTelemetry; init => throw Fixed(); }
    public string? ApiKey { get => inner.ApiKey; init => throw Fixed(); }
    public string? AuthToken { get => inner.AuthToken; init => throw Fixed(); }
    public string? WebhookKey { get => inner.WebhookKey; init => throw Fixed(); }

    public IAnthropicClientWithRawResponse WithRawResponse => inner.WithRawResponse;
    public IModelService Models => inner.Models;
    public IFileService Files => inner.Files;
    public ISkillService Skills => inner.Skills;
    public IUserProfileService UserProfiles => inner.UserProfiles;
    public IOrganizationService Organization => inner.Organization;

    public IMessageService Messages => ContextProxy<IMessageService>.Wrap(inner.Messages, made);
    public IBetaService Beta => ContextProxy<IBetaService>.Wrap(inner.Beta, made);

    public IAnthropicClient WithOptions(Func<ClientOptions, ClientOptions> modifier) =>
        new ContextClient(inner.WithOptions(modifier), made);

    public void Dispose() => inner.Dispose();

    // an init accessor only runs while an object is built, which the application never does with this one
    private static NotSupportedException Fixed() => new("Use WithOptions.");
}
