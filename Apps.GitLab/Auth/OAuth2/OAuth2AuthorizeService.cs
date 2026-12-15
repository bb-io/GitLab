using Apps.GitLab.Constants;
using Apps.Gitlab.Extensions;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Authentication.OAuth2;
using Blackbird.Applications.Sdk.Common.Invocation;
using Microsoft.AspNetCore.WebUtilities;

namespace Apps.Gitlab.Auth.OAuth2;

public class OAuth2AuthorizeService(InvocationContext invocationContext) : BaseInvocable(invocationContext), IOAuth2AuthorizeService
{
    public string GetAuthorizationUrl(Dictionary<string, string> values)
    {
        string bridgeOauthUrl = $"{InvocationContext.UriInfo.BridgeServiceUrl.ToString().TrimEnd('/')}/oauth";

        string connectionType = values.GetConnectionType();
        var authorizationUrl = GetAuthorizationEndpoint(values, connectionType);
        string clientId = values.GetClientId(connectionType);

        var parameters = new Dictionary<string, string>
        {
            { "client_id", clientId },
            { "redirect_uri", $"{InvocationContext.UriInfo.BridgeServiceUrl.ToString().TrimEnd('/')}/AuthorizationCode" },
            { "scope", ApplicationConstants.Scope },
            { "state", values["state"] },
            { "response_type", "code" },
            { "authorization_url", authorizationUrl },
            { "actual_redirect_uri", InvocationContext.UriInfo.AuthorizationCodeRedirectUri.ToString() },
        };

        return QueryHelpers.AddQueryString(bridgeOauthUrl, parameters);
    }

    private static string GetAuthorizationEndpoint(Dictionary<string, string> values, string connectionType)
    {
        return connectionType switch
        {
            ConnectionTypes.OAuth => "https://gitlab.com/oauth/authorize",
            ConnectionTypes.OAuthSelfManaged => $"{OAuth2UrlHelper.GetSelfManagedBaseUrl(values)}/oauth/authorize",
            _ => throw new Exception($"Unsupported connection type for OAuth authorization: {connectionType}")
        };
    }
}
