using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Лимит родителей события (§4.4): parents[] ≤ 64. Канал с большим числом голов
/// не должен ломать публикацию, а чужие события с лишними родителями — приниматься.
/// </summary>
public sealed class ParentsLimitTests : IDisposable
{
    private const int Heads = 100;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "parents-" + Guid.NewGuid().ToString("N"));

    private LiteDbLocalStore? _store;

    public void Dispose()
    {
        _store?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Публикация_при_многих_голов_не_превышает_лимит_родителей()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        var postId = await FillHeadsAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var published = await new PublishTextPost(store, vault, signer, clock)
            .RunAsync("Ещё одна новость", ct);

        var parents = published.Payload["parents"] as JsonArray;
        Assert.NotNull(parents);
        Assert.Equal(ProtocolLimits.MaxParents, parents!.Count);
        Assert.True(
            published.SignedBytes.Length <= ProtocolLimits.MaxSignedEventBytes,
            "Событие не должно превышать лимит 512 КБ.");
    }

    [Fact]
    public async Task Родители_публикации_берутся_от_свежих_голов()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "fresh.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        await FillHeadsAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var heads = await store.LoadChannelHeadsAsync(bootstrap.Identity.ChannelId, ct);
        var published = await new PublishTextPost(store, vault, signer, clock)
            .RunAsync("Новость со свежими родителями", ct);

        var parents = published.Payload["parents"] as JsonArray;
        Assert.NotNull(parents);

        // В родители попадают самые свежие головы: первые головы журнала.
        var expected = heads.Take(ProtocolLimits.MaxParents).ToList();
        var actual = parents!.Select(x => x?.GetValue<string>() ?? string.Empty).ToList();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Комментарий_при_многих_голов_не_превышает_лимит_родителей()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "comment.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        var postId = await FillHeadsAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var comment = await new PublishComment(store, vault, signer, clock)
            .RunAsync(postId, "Комментарий при большом числе голов", ct);

        var parents = comment.Payload["parents"] as JsonArray;
        Assert.NotNull(parents);
        Assert.True(
            parents!.Count <= ProtocolLimits.MaxParents,
            $"Родителей {parents.Count}, а лимит {ProtocolLimits.MaxParents}.");
        Assert.Contains(postId, parents.Select(x => x?.GetValue<string>()));
        Assert.True(comment.SignedBytes.Length <= ProtocolLimits.MaxSignedEventBytes);
    }

    [Fact]
    public void Событие_с_более_чем_64_родителями_отклоняется()
    {
        var material = new byte[32];
        for (var index = 0; index < material.Length; index++)
        {
            material[index] = (byte)(index + 1);
        }

        var pair = Sodium.PublicKeyAuth.GenerateKeyPair(material);
        var fingerprint = KeyFingerprint.Create(pair.PublicKey);

        var manifest = new ChannelManifest(
            "chan:test",
            ProtocolVersion.Current,
            1,
            new ManifestOwner(fingerprint, string.Empty),
            "Канал",
            string.Empty,
            "seed",
            [new ManifestAuthor(fingerprint, string.Empty, ManifestRoles.Owner)],
            ChannelManifest.DefaultPostingPolicy,
            DateTimeOffset.UtcNow);

        var parents = Enumerable
            .Range(0, ProtocolLimits.MaxParents + 1)
            .Select(index => (JsonNode?)("ed25519:" + new string((char)('a' + (index % 26)), 52)))
            .ToArray();

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = "chan:test",
            Author = fingerprint,
            Epoch = 1,
            Lamport = 1,
            Parents = parents.Select(x => x!.GetValue<string>()).ToList(),
            CreatedAt = DateTimeOffset.UtcNow,
            Body = new JsonObject { ["text"] = "Текст", ["allowComments"] = true },
        };

        var signed = EventSigning.Sign(evt, new SodiumEd25519Signer(), pair.PrivateKey, pair.PublicKey);

        var decision = InboundEventPolicy.Evaluate(signed, manifest, new SodiumEd25519Signer(), true, false, false);

        Assert.Equal(InboundDecision.RejectedLimits, decision);
    }

    /// <summary>
    /// Наполняет канал событиями без родителей: получается сто голов, и публикация
    /// обязана уложиться в лимит parents[].
    /// </summary>
    private static async Task<string> FillHeadsAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Roy.Core.Identity.Identity identity,
        ChannelManifest manifest,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var postId = string.Empty;

        for (var index = 0; index < Heads; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = index + 1,
                Parents = [],
                CreatedAt = clock.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["text"] = $"Новость {index}",
                    ["allowComments"] = true,
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken);
            postId = signed.Id;
        }

        return postId;
    }
}
