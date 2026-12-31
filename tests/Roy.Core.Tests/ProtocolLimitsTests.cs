using Roy.Core.Limits;

namespace Roy.Core.Tests;

/// <summary>Значения лимитов зафиксированы в ТЗ §4.4 — тест защищает от случайного дрейфа.</summary>
public sealed class ProtocolLimitsTests
{
    [Fact]
    public void Лимиты_соответствуют_разделу_4_4_ТЗ()
    {
        Assert.Equal(512 * 1024, ProtocolLimits.MaxSignedEventBytes);
        Assert.Equal(128 * 1024, ProtocolLimits.MaxEventPayloadBytes);
        Assert.Equal(5000, ProtocolLimits.MaxPostTextChars);
        Assert.Equal(2000, ProtocolLimits.MaxCommentTextChars);
        Assert.Equal(4096, ProtocolLimits.MaxDirectMessageChars);
        Assert.Equal(64 * 1024, ProtocolLimits.MaxPreviewBytesPerImage);
        Assert.Equal(192 * 1024, ProtocolLimits.MaxPreviewBytesPerPost);
        Assert.Equal(128 * 1024, ProtocolLimits.MaxMetainfoBytesPerMedia);
        Assert.Equal(5, ProtocolLimits.MaxPhotosPerPost);
        Assert.Equal(1, ProtocolLimits.MaxVideosPerPost);
        Assert.Equal(64, ProtocolLimits.MaxParents);
        Assert.Equal(32, ProtocolLimits.MaxAuthorsInManifest);
        Assert.Equal(32, ProtocolLimits.MaxFilesInTorrent);
        Assert.Equal(4, ProtocolLimits.MaxPathDepth);
        Assert.Equal(256 * 1024, ProtocolLimits.MaxSegmentBytes);
        Assert.Equal(500, ProtocolLimits.MaxEventsPerSegment);
        Assert.Equal(64 * 1024, ProtocolLimits.MaxSdpBytes);
        Assert.Equal(4 * 1024, ProtocolLimits.MaxInviteTokenBytes);
        Assert.Equal(16 * 1024, ProtocolLimits.MaxDirectMessageEnvelopeBytes);
        Assert.Equal(5, ProtocolLimits.MaxPublishesPerMinute);
        Assert.Equal(60, ProtocolLimits.MaxPublishesPerHour);
    }
}