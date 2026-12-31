using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Ui.Controls;

namespace Roy.Core.Tests;

/// <summary>
/// Перенос личности устройства (ID-05): экспорт в двух частях, импорт с подтверждением,
/// проверка QR-кода сканером и запрет двух активных копий ключа (§5.4).
/// </summary>
public sealed class IdentityTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "identity-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Экспорт_даёт_две_части_и_импорт_на_новом_устройстве_принимает_ключ()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TestNode(_root, "source");
        using var target = new TestNode(_root, "target");

        var bootstrap = await source.Bootstrap.RunAsync(ct);
        var export = new ExportIdentity(source.Vault, source.Signer, source.Clock);
        var parts = await export.RunAsync(null, ct);

        Assert.StartsWith("roy://key/", parts.KeyPart, StringComparison.Ordinal);
        Assert.StartsWith("roy://keysig/", parts.SignaturePart, StringComparison.Ordinal);

        // Часть 2 — подпись владельца над частью 1: домен roy-identity-export-v1 (§5.3).
        Assert.True(IdentityTransfer.TryGetKeyToken(parts.KeyPart, out var token, out _));
        Assert.NotNull(token);
        var signature = source.Signer.Sign(
            IdentityTransfer.SigningInput(token!),
            bootstrap.Identity.Keys.Ed25519SecretKey,
            bootstrap.Identity.Keys.Ed25519PublicKey);

        Assert.True(IdentityTransfer.TryParseSignatureUri(parts.SignaturePart, out var parsed, out var fingerprint, out _));
        Assert.Equal(signature, parsed);
        Assert.Equal(bootstrap.Identity.Fingerprint, fingerprint);

        // Предпросмотр импорта: предупреждение о необратимости показывается до импорта.
        var import = new ImportIdentity(target.Vault, target.Signer);
        var preview = await import.PreviewAsync(parts.KeyPart, parts.SignaturePart, null, ct);

        Assert.True(preview.Accepted, preview.Error);
        Assert.Equal(bootstrap.Identity.Fingerprint, preview.Fingerprint);
        Assert.Equal(bootstrap.Identity.ChannelId, preview.ChannelId);
        Assert.Contains("Две активные копии ключа запрещены", preview.Warning!, StringComparison.Ordinal);

        // Импорт требует явного подтверждения.
        var unconfirmed = await import.RunAsync(parts.KeyPart, parts.SignaturePart, null, confirmed: false, ct);
        Assert.False(unconfirmed.Imported);
        Assert.Contains("подтверждения", unconfirmed.Error!, StringComparison.Ordinal);

        var result = await import.RunAsync(parts.KeyPart, parts.SignaturePart, null, confirmed: true, ct);
        Assert.True(result.Imported, result.Error);

        // Новое устройство получает тот же отпечаток и тот же канал.
        var imported = await target.Vault.LoadAsync(ct);
        Assert.NotNull(imported);
        Assert.Equal(bootstrap.Identity.Fingerprint, imported!.Fingerprint);
        Assert.Equal(bootstrap.Identity.ChannelId, imported.ChannelId);

        // Импортированным ключом можно подписывать события от имени того же автора.
        var signed = EventSigning.Sign(
            new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = imported.ChannelId,
                Author = imported.Fingerprint,
                Epoch = 1,
                Lamport = 1,
                Parents = [],
                CreatedAt = source.Clock.UtcNow,
                Body = new JsonObject { ["text"] = "Подпись перенесённым ключом" },
            },
            target.Signer,
            imported.Keys.Ed25519SecretKey,
            imported.Keys.Ed25519PublicKey);

        Assert.True(EventSigning.Verify(signed, source.Signer, bootstrap.Identity.Keys.Ed25519PublicKey));
    }

    [Fact]
    public async Task QR_обе_части_читаются_сканером_без_потерь()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TestNode(_root, "source");

        var export = new ExportIdentity(source.Vault, source.Signer, source.Clock);
        var parts = await export.RunAsync(null, ct);

        // Код строится из той же матрицы, которую рисует интерфейс, и читается сторонним сканером.
        Assert.True(QrMatrix.TryCreate(parts.KeyPart, out var keyMatrix, out var error), error);
        Assert.NotNull(keyMatrix);
        Assert.Equal(parts.KeyPart, Decode(keyMatrix!));

        Assert.True(QrMatrix.TryCreate(parts.SignaturePart, out var sigMatrix, out error), error);
        Assert.NotNull(sigMatrix);
        Assert.Equal(parts.SignaturePart, Decode(sigMatrix!));

        await Task.CompletedTask;
    }

    [Fact]
    public async Task Приглашение_канала_помещается_в_QR_код()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new TestNode(_root, "owner");

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var invite = await owner.CreateInvite.RunAsync(bootstrap.Identity.ChannelId, ct);
        Assert.True(invite.Created, invite.Error);
        Assert.NotNull(invite.Link);

        // Ссылка-приглашение показывается в виде QR (AU-03): содержимое не усекается.
        Assert.True(QrMatrix.TryCreate(invite.Link!, out var matrix, out var error), error);
        Assert.NotNull(matrix);
        Assert.Equal(invite.Link, Decode(matrix!));
    }

    [Fact]
    public async Task Импорт_с_неверной_кодовой_фразой_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TestNode(_root, "source");
        using var target = new TestNode(_root, "target");

        var export = new ExportIdentity(source.Vault, source.Signer, source.Clock);
        var parts = await export.RunAsync("правильная фраза", ct);

        var import = new ImportIdentity(target.Vault, target.Signer);

        var wrong = await import.PreviewAsync(parts.KeyPart, parts.SignaturePart, "неверная фраза", ct);
        Assert.False(wrong.Accepted);
        Assert.Contains("Кодовая фраза неверна", wrong.Error!, StringComparison.Ordinal);

        var right = await import.PreviewAsync(parts.KeyPart, parts.SignaturePart, "правильная фраза", ct);
        Assert.True(right.Accepted, right.Error);

        var result = await import.RunAsync(parts.KeyPart, parts.SignaturePart, "правильная фраза", confirmed: true, ct);
        Assert.True(result.Imported, result.Error);
    }

    [Fact]
    public async Task Импорт_с_подделанной_подписью_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TestNode(_root, "source");
        using var target = new TestNode(_root, "target");

        var export = new ExportIdentity(source.Vault, source.Signer, source.Clock);
        var parts = await export.RunAsync(null, ct);

        // Подпись подменяется: тело остаётся корректным, но байт подписи изменён.
        var tampered = TamperSignature(parts.SignaturePart);
        var import = new ImportIdentity(target.Vault, target.Signer);

        var preview = await import.PreviewAsync(parts.KeyPart, tampered, null, ct);
        Assert.False(preview.Accepted);
        Assert.Contains("Подпись владельца неверна", preview.Error!, StringComparison.Ordinal);

        var result = await import.RunAsync(parts.KeyPart, tampered, null, confirmed: true, ct);
        Assert.False(result.Imported);
    }

    [Fact]
    public async Task Вторая_активная_копия_ключа_на_том_же_устройстве_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TestNode(_root, "source");

        var export = new ExportIdentity(source.Vault, source.Signer, source.Clock);
        var parts = await export.RunAsync(null, ct);

        // На этом устройстве ключ уже активен — вторая копия запрещена (ID-05).
        var import = new ImportIdentity(source.Vault, source.Signer);
        var result = await import.RunAsync(parts.KeyPart, parts.SignaturePart, null, confirmed: true, ct);

        Assert.False(result.Imported);
        Assert.Contains("две копии запрещены", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Две_активные_копии_в_сети_дают_конфликт_вилки()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");

        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        // Первый экземпляр ключа публикует пост: lamport = 1.
        var post = await node.Publish.RunAsync("Пост первым экземпляром ключа", ct);
        Assert.Equal(1, post.Payload["lamport"]?.GetValue<long>());

        // Второй экземпляр того же ключа публикует другое событие с тем же lamport.
        var manifest = await node.Store.LoadManifestAsync(channelId, ct);
        var fork = EventSigning.Sign(
            new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = channelId,
                Author = bootstrap.Identity.Fingerprint,
                Epoch = manifest!.Epoch,
                Lamport = 1,
                Parents = [],
                CreatedAt = node.Clock.UtcNow,
                Body = new JsonObject { ["text"] = "Пост вторым экземпляром ключа", ["allowComments"] = true },
            },
            node.Signer,
            bootstrap.Identity.Keys.Ed25519SecretKey,
            bootstrap.Identity.Keys.Ed25519PublicKey);

        Assert.NotEqual(post.Id, fork.Id);

        var transport = new QueueTransport();
        transport.Enqueue(fork);

        var sync = new SyncChannelEvents(node.Store, transport, node.Signer, node.Clock);
        var report = await sync.RunAsync(ct);

        // Расхождение по §5.4: вилка, а не обычное принятие события.
        Assert.True(report.Conflicts >= 1, "Конфликт вилки не зафиксирован.");
        Assert.Contains("two-active-key-copies", report.Rejections);
        Assert.Equal(0, report.Accepted);
    }

    /// <summary>Заменяет байт подписи в части 2 переноса, сохраняя корректность тела.</summary>
    private static string TamperSignature(string signaturePart)
    {
        const string prefix = "roy://keysig/";
        var token = signaturePart[prefix.Length..];
        var json = JsonNode.Parse(Hashing.Base64UrlDecode(token))!.AsObject();

        var signature = Convert.FromBase64String(json["sig"]!.GetValue<string>()!);
        signature[0] ^= 0xFF;
        json["sig"] = Convert.ToBase64String(signature);

        return prefix + Hashing.Base64Url(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    /// <summary>
    /// Расшифровка матрицы QR сторонним сканером: тихая зона добавляется, как её видит камера.
    /// </summary>
    private static string Decode(QrMatrix matrix)
    {
        const int quiet = 4;
        const int scale = 4;
        var size = (matrix.Size + quiet * 2) * scale;

        // 0 — тёмный модуль, 255 — светлый: так сканер видит код. Тихая зона — светлая.
        var pixels = new byte[size * size];
        Array.Fill(pixels, (byte)255);
        for (var y = 0; y < matrix.Size; y++)
        {
            for (var x = 0; x < matrix.Size; x++)
            {
                if (!matrix[x, y])
                {
                    continue;
                }

                for (var dy = 0; dy < scale; dy++)
                {
                    for (var dx = 0; dx < scale; dx++)
                    {
                        var px = (x + quiet) * scale + dx;
                        var py = (y + quiet) * scale + dy;
                        pixels[py * size + px] = 0;
                    }
                }
            }
        }

        var source = new ZXing.RGBLuminanceSource(pixels, size, size, ZXing.RGBLuminanceSource.BitmapFormat.Gray8);
        var reader = new ZXing.QrCode.QRCodeReader();
        var binarizer = new ZXing.Common.GlobalHistogramBinarizer(source);
        var hints = new Dictionary<ZXing.DecodeHintType, object>
        {
            [ZXing.DecodeHintType.PURE_BARCODE] = true,
        };

        var result = reader.decode(new ZXing.BinaryBitmap(binarizer), hints);
        Assert.NotNull(result);
        return result!.Text;
    }
}

/// <summary>Транспорт, отдающий заранее подготовленные события.</summary>
internal sealed class QueueTransport : ISyncTransport
{
    private readonly List<SignedEvent> _events = [];

    public bool IsAvailable => true;

    public string Description => "Тестовый транспорт с очередью событий.";

    public void Enqueue(SignedEvent evt) => _events.Add(evt);

    public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SignedEvent>>(_events.ToArray());
}
