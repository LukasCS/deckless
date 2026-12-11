namespace Deckless.Obs;

/// <summary>Numbers from the obs-websocket 5.x protocol that Deckless uses.</summary>
public static class ObsProtocol
{
    public const string SubProtocol = "obswebsocket.json";
    public const int RpcVersion = 1;

    public static class OpCode
    {
        public const int Hello = 0;
        public const int Identify = 1;
        public const int Identified = 2;
        public const int Event = 5;
        public const int Request = 6;
        public const int RequestResponse = 7;
    }

    public static class CloseCode
    {
        public const int NotIdentified = 4007;
        public const int AlreadyIdentified = 4008;
        public const int AuthenticationFailed = 4009;
        public const int UnsupportedRpcVersion = 4010;
    }

    public static class RequestStatus
    {
        public const int Success = 100;
        public const int MissingRequestField = 300;
        public const int UnknownRequestType = 204;
        public const int ResourceNotFound = 600;
    }

    /// <summary>EventSubscription.Scenes (1 &lt;&lt; 2).</summary>
    public const int ScenesEventSubscription = 1 << 2;
}
