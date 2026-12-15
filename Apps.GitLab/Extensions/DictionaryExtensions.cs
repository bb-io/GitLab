using Apps.GitLab.Constants;
using Blackbird.Applications.Sdk.Common.Connections;

namespace Apps.Gitlab.Extensions;

public static class DictionaryExtensions
{
    public static string GetClientId(this Dictionary<string, string> values, string connectionType)
    {
        return connectionType switch
        {
            ConnectionTypes.OAuth => ApplicationConstants.ClientId,
            ConnectionTypes.OAuthSelfManaged => values[CredNames.ClientId],
            _ => throw new Exception($"Unsupported connection type for OAuth client ID: {connectionType}")
        };
    }
    
    public static string GetConnectionType(this Dictionary<string, string> values)
    {
        var connectionType = values[nameof(ConnectionPropertyGroup)];

        return ConnectionTypes.SupportedConnectionTypes.Contains(connectionType)
            ? connectionType
            : throw new Exception($"Unsupported connection type: {connectionType}");
    }
    
    public static string GetClientSecret(this Dictionary<string, string> values, string connectionType)
    {
        return connectionType switch
        {
            ConnectionTypes.OAuth => ApplicationConstants.ClientSecret,
            ConnectionTypes.OAuthSelfManaged => values[CredNames.ClientSecret],
            _ => throw new Exception($"Unsupported connection type for OAuth client secret: {connectionType}")
        };
    }
}