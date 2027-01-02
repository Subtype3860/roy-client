using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Начинка стендов замеров (§10.1): локальная база с постами и комментариями.
/// Стенд интерфейса и стенд прокрутки берут одинаковые данные — тогда их
/// числа можно сравнивать между собой.
/// </summary>
internal static class BenchData
{
    /// <summary>
    /// Готовит базу: личность устройства, посты и комментарий к каждому.
    /// </summary>
    internal static async Task<BenchDataset> PrepareAsync(
        string root,
        int posts,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);

        var store = new LiteDbLocalStore(Path.Combine(root, "roy.db"));
        var secrets = DesktopSecretStore.Create(Path.Combine(root, "secrets"));
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), secrets, store);
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock)
            .RunAsync(cancellationToken)
            .ConfigureAwait(false);

        var postIds = await CreatePostsAsync(
            store,
            signer,
            bootstrap.Identity,
            bootstrap.Manifest,
            posts,
            cancellationToken).ConfigureAwait(false);

        await CreateCommentsAsync(
            store,
            signer,
            bootstrap.Identity,
            bootstrap.Manifest,
            postIds,
            cancellationToken).ConfigureAwait(false);

        return new BenchDataset(store, bootstrap.Identity, vault, signer, clock);
    }

    /// <summary>Посты канала: подписанные события типа post.create.</summary>
    private static async Task<IReadOnlyList<string>> CreatePostsAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Identity identity,
        ChannelManifest manifest,
        int count,
        CancellationToken cancellationToken)
    {
        var postIds = new List<string>(count);

        for (var index = 0; index < count; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = index + 1,

                // Новость ссылается на предыдущую: журнал остаётся связным и
                // число голов канала не растёт (§5.11).
                Parents = postIds.Count > 0 ? [postIds[^1]] : [],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["text"] = $"Новость номер {index} для замера ленты",
                    ["allowComments"] = true,
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken).ConfigureAwait(false);
            postIds.Add(signed.Id);
        }

        return postIds;
    }

    /// <summary>Комментарии к постам: подписанные события типа post.comment.</summary>
    private static async Task CreateCommentsAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Identity identity,
        ChannelManifest manifest,
        IReadOnlyList<string> postIds,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < postIds.Count; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostComment,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = postIds.Count + index + 1,
                Parents = [postIds[index]],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["postId"] = postIds[index],
                    ["text"] = $"Комментарий номер {index}",
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Готовая начинка стенда: база, личность и часы.</summary>
internal sealed class BenchDataset : IDisposable
{
    public BenchDataset(
        LiteDbLocalStore store,
        Identity identity,
        SodiumIdentityVault vault,
        SodiumEd25519Signer signer,
        IClock clock)
    {
        Store = store;
        Identity = identity;
        Vault = vault;
        Signer = signer;
        Clock = clock;
    }

    public LiteDbLocalStore Store { get; }

    public Identity Identity { get; }

    /// <summary>Хранилище личности: нужно стенду публикации.</summary>
    public SodiumIdentityVault Vault { get; }

    /// <summary>Подписант: события в базе должны быть подписаны.</summary>
    public SodiumEd25519Signer Signer { get; }

    public IClock Clock { get; }

    public void Dispose() => Store.Dispose();
}
