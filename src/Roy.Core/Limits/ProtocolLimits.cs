namespace Roy.Core.Limits;

/// <summary>Численные лимиты протокола версии 1 (§4.4).</summary>
public static class ProtocolLimits
{
    public const int MaxSignedEventBytes = 512 * 1024;
    public const int MaxEventPayloadBytes = 128 * 1024;

    public const int MaxPostTextChars = 5000;
    public const int MaxCommentTextChars = 2000;
    public const int MaxDirectMessageChars = 4096;

    public const int MaxPreviewBytesPerImage = 64 * 1024;
    public const int MaxPreviewBytesPerPost = 192 * 1024;

    public const int MaxMetainfoBytesPerMedia = 128 * 1024;
    public const int MaxMetainfoEventBytes = 512 * 1024;

    public const int MaxPhotosPerPost = 5;
    public const int MaxVideosPerPost = 1;

    public const int MaxParents = 64;
    public const int MaxAuthorsInManifest = 32;

    public const int MaxFilesInTorrent = 32;
    public const int MaxPathDepth = 4;
    public const int MaxFileNameBytes = 255;

    public const int MaxSegmentBytes = 256 * 1024;
    public const int MaxEventsPerSegment = 500;

    public const int MaxSdpBytes = 64 * 1024;
    public const int MaxIceCandidateBytes = 2 * 1024;

    public const int MaxInviteTokenBytes = 4 * 1024;
    public const int MaxDirectMessageEnvelopeBytes = 16 * 1024;

    public const double GossipEventsPerSecond = 5;
    public const int GossipBurst = 20;

    public const int MaxPublishesPerMinute = 5;
    public const int MaxPublishesPerHour = 60;

    public const int MaxLibp2pConnections = 64;
    public const int MaxConnectionsPerTorrent = 80;
    public const int MaxConnectionsPerSession = 200;
}