using Roy.Core.Calls;

namespace Roy.Core.Tests;

/// <summary>
/// Профиль звонка (§5.10): разрешение и выравнивание кадра.
/// Кодек VP9 выравнивает шаг кадра по четырём пикселям: ширина профиля кратна четырём,
/// иначе принятый кадр приходит обрезанным по высоте.
/// </summary>
public sealed class CallProfileTests
{
    [Fact]
    public void Ширина_профиля_звонка_кратна_четырём()
    {
        foreach (var width in new[] { 320, 480, 640, 854, 960, 1280 })
        {
            var profile = CallCodecPolicy.ProfileFor(width, 480, 30);

            Assert.Equal(0, profile.Width % 4);
            Assert.Equal(0, profile.Height % 2);
            Assert.True(profile.Width > 0);
            Assert.True(profile.Height > 0);
        }
    }

    [Fact]
    public void Стартовый_профиль_не_превышает_ограничений_звонка()
    {
        var profile = CallCodecPolicy.ProfileFor(
            CallCodecPolicy.StartWidth,
            CallCodecPolicy.StartHeight,
            30);

        Assert.True(profile.Width <= CallCodecPolicy.MaxWidth);
        Assert.True(profile.Height <= CallCodecPolicy.MaxHeight);
        Assert.True(profile.FrameRate <= CallCodecPolicy.MaxFrameRate);
        Assert.Equal(CallCodecPolicy.StartBitrateKbps, profile.BitrateKbps);
    }

    [Fact]
    public void Профиль_для_большого_разрешения_ограничен_сверху()
    {
        var profile = CallCodecPolicy.ProfileFor(1920, 1080, 60);

        Assert.True(profile.Width <= CallCodecPolicy.MaxWidth);
        Assert.True(profile.Height <= CallCodecPolicy.MaxHeight);
        Assert.True(profile.FrameRate <= CallCodecPolicy.MaxFrameRate);
        Assert.True(profile.BitrateKbps <= CallCodecPolicy.MaxBitrateKbps);
    }
}
