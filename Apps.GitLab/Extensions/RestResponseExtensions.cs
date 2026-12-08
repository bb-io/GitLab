using System.Net;
using RestSharp;

namespace Apps.Gitlab.Extensions;

public static class RestResponseExtensions
{
    public static bool IsRetryable(this RestResponse response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return true;

        if (response.Request.Method != Method.Get)
            return false;

        return response.IsRetryableServerError() || response.IsTransportFailure();
    }
    
    public static bool IsTransportFailure(this RestResponse response)
    {
        return response.StatusCode == 0 && response.ResponseStatus is ResponseStatus.Error or ResponseStatus.TimedOut;
    }

    private static bool IsRetryableServerError(this RestResponse response)
    {
        HttpStatusCode[] retryableServerErrors =
        [
            HttpStatusCode.BadGateway,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.GatewayTimeout
        ];
        
        return retryableServerErrors.Contains(response.StatusCode);
    }
}