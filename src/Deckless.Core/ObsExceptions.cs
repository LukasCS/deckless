namespace Deckless.Obs;

public class ObsException : Exception
{
    public ObsException() { }
    public ObsException(string message) : base(message) { }
    public ObsException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>OBS refused the password, or asked for one when none was configured.</summary>
public sealed class ObsAuthenticationException : ObsException
{
    public ObsAuthenticationException() { }
    public ObsAuthenticationException(string message) : base(message) { }
    public ObsAuthenticationException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>OBS answered a request with a status other than success.</summary>
public sealed class ObsRequestException : ObsException
{
    public ObsRequestException() { }
    public ObsRequestException(string message) : base(message) { }
    public ObsRequestException(string message, Exception inner) : base(message, inner) { }

    public ObsRequestException(string requestType, int code, string? comment)
        : base($"{requestType} failed with code {code}{(string.IsNullOrEmpty(comment) ? "" : ": " + comment)}")
    {
        RequestType = requestType;
        Code = code;
        Comment = comment;
    }

    public string? RequestType { get; }
    public int Code { get; }
    public string? Comment { get; }
}

/// <summary>The connection closed or was never open when a request needed it.</summary>
public sealed class ObsNotConnectedException : ObsException
{
    public ObsNotConnectedException() { }
    public ObsNotConnectedException(string message) : base(message) { }
    public ObsNotConnectedException(string message, Exception inner) : base(message, inner) { }
}
