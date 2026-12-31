using Roy.Core.Channels;
using Roy.Core.Protocol;

namespace Roy.Core.Tests;

public sealed class ManifestConflictTests
{
    private const string OwnerKey = "ed25519:owner";
    private const string ForeignKey = "ed25519:foreign";

    private static ChannelManifest Manifest(string owner, int epoch, string name = "Канал") => new(
        "chan:test",
        ProtocolVersion.Current,
        epoch,
        new ManifestOwner(owner, "x25519:" + owner),
        name,
        "Описание",
        "ed25519:seed",
        [new ManifestAuthor(owner, "x25519:" + owner, ManifestRoles.Owner)],
        ChannelManifest.DefaultPostingPolicy,
        new DateTimeOffset(2026, 12, 29, 9, 30, 0, TimeSpan.Zero));

    [Fact]
    public void Первая_версия_применяется()
    {
        var result = ManifestConflictResolver.Resolve(null, Manifest(OwnerKey, 1), OwnerKey);

        Assert.Equal(ManifestResolutionKind.Applied, result.Kind);
    }

    [Fact]
    public void Большая_эпоха_того_же_владельца_применяется()
    {
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 3),
            Manifest(OwnerKey, 4),
            OwnerKey);

        Assert.Equal(ManifestResolutionKind.Applied, result.Kind);
        Assert.Equal(4, result.Epoch);
    }

    [Fact]
    public void Равная_эпоха_с_другим_содержимым_даёт_конфликт()
    {
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 3),
            Manifest(OwnerKey, 3, name: "Другое название"),
            OwnerKey);

        Assert.Equal(ManifestResolutionKind.Conflict, result.Kind);
        Assert.Equal(ManifestConflictResolver.ReasonEpochConflict, result.Reason);
    }

    [Fact]
    public void Равная_эпоха_и_разные_подписи_дают_конфликт()
    {
        // §5.4, правило 2: равная эпоха и разные подписи владельца — конфликт.
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 3),
            Manifest(OwnerKey, 3),
            OwnerKey,
            trustedSignature: [1, 2, 3],
            candidateSignature: [4, 5, 6]);

        Assert.Equal(ManifestResolutionKind.Conflict, result.Kind);
        Assert.Equal(ManifestConflictResolver.ReasonEpochConflict, result.Reason);
    }

    [Fact]
    public void Равная_эпоха_и_та_же_подпись_не_меняют_состояние()
    {
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 3),
            Manifest(OwnerKey, 3),
            OwnerKey,
            trustedSignature: [1, 2, 3],
            candidateSignature: [1, 2, 3]);

        Assert.Equal(ManifestResolutionKind.Unchanged, result.Kind);
    }

    [Fact]
    public void Чужой_владелец_отклоняется_как_захват_канала()
    {
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 1),
            Manifest(ForeignKey, 99),
            OwnerKey);

        Assert.Equal(ManifestResolutionKind.Rejected, result.Kind);
        Assert.Equal(ManifestConflictResolver.ReasonOwnerMismatch, result.Reason);
    }

    [Fact]
    public void Старая_эпоха_отклоняется()
    {
        var result = ManifestConflictResolver.Resolve(
            Manifest(OwnerKey, 5),
            Manifest(OwnerKey, 2),
            OwnerKey);

        Assert.Equal(ManifestResolutionKind.Rejected, result.Kind);
        Assert.Equal(ManifestConflictResolver.ReasonStale, result.Reason);
    }
}
