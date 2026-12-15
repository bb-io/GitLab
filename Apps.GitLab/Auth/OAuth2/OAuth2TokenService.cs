using System.Globalization;
using Apps.GitLab.Constants;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Authentication.OAuth2;
using Blackbird.Applications.Sdk.Common.Invocation;
using Microsoft.AspNetCore.WebUtilities;
using System.Text.Json;
using Apps.Gitlab.Extensions;

namespace Apps.Gitlab.Auth.OAuth2;

public class OAuth2TokenService(InvocationContext invocationContext)
    : BaseInvocable(invocationContext), IOAuth2TokenService, ITokenRefreshable
{
    private const string ExpiresAtKeyName = "expires_at";
    private const int ExpireMinutesBuffer = 10;

    public bool IsRefreshToken(Dictionary<string, string> values)
    {
        return values.TryGetValue(ExpiresAtKeyName, out var expireValue) &&
               DateTime.UtcNow.AddMinutes(ExpireMinutesBuffer) > DateTime.Parse(expireValue, CultureInfo.InvariantCulture);
    }

    // Access token lifetime - 2 hrs
    // https://docs.gitlab.com/api/rest/authentication/#oauth-20-tokens
    public int? GetRefreshTokenExprireInMinutes(Dictionary<string, string> values)
    {
        if (!values.TryGetValue(ExpiresAtKeyName, out var expireValue))
            return null;

        if (!DateTime.TryParse(expireValue, CultureInfo.InvariantCulture, out var expireDate))
            return null;

        var difference = expireDate - DateTime.UtcNow;

        return (int)difference.TotalMinutes - ExpireMinutesBuffer;
    }

    public async Task<Dictionary<string, string>> RefreshToken(
        Dictionary<string, string> values,
        CancellationToken cancellationToken)
    {
        const string grantType = "refresh_token";

        string connectionType = values.GetConnectionType();

        var bodyParameters = new Dictionary<string, string>
        {
            { "grant_type", grantType },
            { "client_id", values.GetClientId(connectionType) },
            { "client_secret", values.GetClientSecret(connectionType) },
            { "refresh_token", values["refresh_token"] },
            { "redirect_uri", $"{InvocationContext.UriInfo.BridgeServiceUrl.ToString().TrimEnd('/')}/AuthorizationCode" },
        };

        var tokenUrl = GetTokenEndpoint(values, connectionType);
        return await RequestToken(tokenUrl, bodyParameters, cancellationToken);
    }

    public async Task<Dictionary<string, string?>> RequestToken(
        string state,
        string code,
        Dictionary<string, string> values,
        CancellationToken cancellationToken)
    {
        string connectionType = values.GetConnectionType();

        var bodyParameters = new Dictionary<string, string>
        {
            { "grant_type", "authorization_code" },
            { "client_id", values.GetClientId(connectionType) },
            { "client_secret", values.GetClientSecret(connectionType) },
            { "code", code },
            { "redirect_uri", $"{InvocationContext.UriInfo.BridgeServiceUrl.ToString().TrimEnd('/')}/AuthorizationCode" },
        };

        var tokenUrl = GetTokenEndpoint(values, connectionType);
        var result = await RequestToken(tokenUrl, bodyParameters, cancellationToken);

        return result.ToDictionary(x => x.Key, x => (string?)x.Value);
    }

    public Task RevokeToken(Dictionary<string, string> values)
    {
        throw new NotImplementedException();
    }

    private static async Task<Dictionary<string, string>> RequestToken(
        string tokenUrl,
        Dictionary<string, string> bodyParameters,
        CancellationToken cancellationToken)
    {
        var utcNow = DateTime.UtcNow;

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Add("Accept", "application/json");

        var url = QueryHelpers.AddQueryString(tokenUrl, bodyParameters);
        using var response = await httpClient.PostAsync(url, null, cancellationToken);

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new Exception($"GitLab token request failed. Status: {(int)response.StatusCode}. Response: {responseContent}");

        var resultDictionary = JsonSerializer.Deserialize<Dictionary<string, object>>(responseContent)?
            .ToDictionary(x => x.Key, x => x.Value?.ToString())
            ?? throw new InvalidOperationException($"Invalid response content: {responseContent}");

        if (!resultDictionary.TryGetValue("expires_in", out var expiresInValue) || string.IsNullOrWhiteSpace(expiresInValue))
            return resultDictionary!;

        var expiresIn = int.Parse(expiresInValue);
        var expiresAt = utcNow.AddSeconds(expiresIn);
        resultDictionary[ExpiresAtKeyName] = expiresAt.ToString(CultureInfo.InvariantCulture);

        return resultDictionary!;
    }

    private static string GetTokenEndpoint(Dictionary<string, string> values, string connectionType)
    {
        return connectionType switch
        {
            ConnectionTypes.OAuth => "https://gitlab.com/oauth/token",
            ConnectionTypes.OAuthSelfManaged => $"{OAuth2UrlHelper.GetSelfManagedBaseUrl(values)}/oauth/token",
            _ => throw new Exception($"Unsupported connection type for OAuth token exchange: {connectionType}")
        };
    }
}
