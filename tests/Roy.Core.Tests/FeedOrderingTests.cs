using Roy.Core.Channels;

namespace Roy.Core.Tests;

public sealed class FeedOrderingTests
{
    [Fact]
    public void Нормальное_время_не_изменяется()
    {
        var created = new DateTimeOffset(2026, 12, 29, 9, 41, 0, TimeSpan.Zero);
        var received = new DateTimeOffset(2026, 12, 29, 9, 42, 0, TimeSpan.Zero);

        var effective = FeedOrdering.EffectiveCreatedAt(created, received, out var suspicious);

        Assert.Equal(created, effective);
        Assert.False(suspicious);
    }

    [Fact]
    public void Время_из_будущего_обрезается_до_пяти_минут()
    {
        var received = new DateTimeOffset(2026, 12, 29, 9, 42, 0, TimeSpan.Zero);
        var created = received.AddDays(3);

        var effective = FeedOrdering.EffectiveCreatedAt(created, received, out var suspicious);

        Assert.Equal(received.AddMinutes(5), effective);
        Assert.True(suspicious);
    }

    [Fact]
    public void Лёгкий_перекос_в_будущее_не_считается_подозрительным()
    {
        var received = new DateTimeOffset(2026, 12, 29, 9, 42, 0, TimeSpan.Zero);
        var created = received.AddMinutes(3);

        var effective = FeedOrdering.EffectiveCreatedAt(created, received, out var suspicious);

        Assert.Equal(created, effective);
        Assert.False(suspicious);
    }
}