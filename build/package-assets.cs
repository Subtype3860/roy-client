#:package SkiaSharp@3.119.4
#:package SkiaSharp.NativeAssets.Win32@3.119.4

// Генератор ресурсов упаковки (§13): иконки для MSIX, AppImage, .deb и DMG.
// Запуск: dotnet run build/package-assets.cs -- <исходная иконка> <каталог вывода>

using SkiaSharp;

if (args.Length < 2)
{
    Console.Error.WriteLine("Использование: dotnet run build/package-assets.cs -- <иконка.png> <каталог>");
    return 1;
}

var source = args[0];
var output = args[1];

// Палитра приложения: бумага, тёмный лес и оранжевый акцент.
var paper = new SKColor(0xF3, 0xF0, 0xE8);

using var bitmap = SKBitmap.Decode(source);
if (bitmap is null)
{
    Console.Error.WriteLine("Не удалось прочитать исходное изображение: " + source);
    return 1;
}

Console.WriteLine($"Исходник: {bitmap.Width}x{bitmap.Height}");

// Границы эмблемы ищем по оранжевым пикселям: эмблема — единственная оранжевая часть.
var minX = bitmap.Width;
var minY = bitmap.Height;
var maxX = 0;
var maxY = 0;

for (var y = 0; y < bitmap.Height; y++)
{
    for (var x = 0; x < bitmap.Width; x++)
    {
        var pixel = bitmap.GetPixel(x, y);
        if (pixel.Red < 190 || pixel.Green is < 40 or > 150 || pixel.Blue > 90)
        {
            continue;
        }

        if (x < minX) minX = x;
        if (y < minY) minY = y;
        if (x > maxX) maxX = x;
        if (y > maxY) maxY = y;
    }
}

if (maxX <= minX || maxY <= minY)
{
    Console.Error.WriteLine("Эмблема не найдена в исходном изображении.");
    return 1;
}

Console.WriteLine($"Эмблема: {minX},{minY} — {maxX},{maxY}");

// Знак лежит на тёмном шестиугольнике, поэтому берём его целиком: поля добавляем
// по краям, иначе подложка знака обрезается.
var emblemHeight = maxY - minY;
var padY = emblemHeight * 0.12f;
var padX = emblemHeight * 0.06f;

var emblem = new SKRect(
    Math.Max(0, minX - padX),
    Math.Max(0, minY - padY),
    Math.Min(bitmap.Width, maxX + 1 + padX),
    Math.Min(bitmap.Height, maxY + 1 + padY));

Directory.CreateDirectory(output);

var msixAssets = Path.Combine(output, "assets", "msix");
Directory.CreateDirectory(msixAssets);

// Квадратные иконки: вся плитка приложения целиком.
Square(bitmap, Path.Combine(msixAssets, "Square44x44Logo.png"), 44);
Square(bitmap, Path.Combine(msixAssets, "Square150x150Logo.png"), 150);
Square(bitmap, Path.Combine(msixAssets, "StoreLogo.png"), 50);
Square(bitmap, Path.Combine(msixAssets, "LockScreenLogo.png"), 24);
Square(bitmap, Path.Combine(output, "assets", "roy-512.png"), 512);

// Широкие и заставка: эмблема на бумажном фоне.
Wide(bitmap, emblem, Path.Combine(msixAssets, "Wide310x150Logo.png"), 310, 150, paper, 0.72f);
Wide(bitmap, emblem, Path.Combine(msixAssets, "SplashScreen.png"), 620, 300, paper, 0.62f);

// Набор значка для macOS: iconutil собирает из него AppIcon.icns.
var iconset = Path.Combine(output, "assets", "iconset");
Square(bitmap, Path.Combine(iconset, "icon_16x16.png"), 16);
Square(bitmap, Path.Combine(iconset, "icon_16x16@2x.png"), 32);
Square(bitmap, Path.Combine(iconset, "icon_32x32.png"), 32);
Square(bitmap, Path.Combine(iconset, "icon_32x32@2x.png"), 64);
Square(bitmap, Path.Combine(iconset, "icon_128x128.png"), 128);
Square(bitmap, Path.Combine(iconset, "icon_128x128@2x.png"), 256);
Square(bitmap, Path.Combine(iconset, "icon_256x256.png"), 256);
Square(bitmap, Path.Combine(iconset, "icon_256x256@2x.png"), 512);
Square(bitmap, Path.Combine(iconset, "icon_512x512.png"), 512);
Square(bitmap, Path.Combine(iconset, "icon_512x512@2x.png"), 1024);

Console.WriteLine("Ресурсы готовы: " + output);
return 0;

// Квадратная иконка: вся плитка приложения, вписанная в квадрат.
void Square(SKBitmap image, string path, int size)
{
    using var target = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var canvas = new SKCanvas(target);
    canvas.Clear(SKColors.Transparent);

    var scale = (float)size / Math.Max(image.Width, image.Height);
    var matrix = SKMatrix.CreateScale(scale, scale);
    matrix.TransX = (size - image.Width * scale) / 2f;
    matrix.TransY = (size - image.Height * scale) / 2f;

    canvas.SetMatrix(matrix);
    canvas.DrawBitmap(image, 0, 0);
    canvas.SetMatrix(SKMatrix.Identity);

    Save(target, path);
}

// Эмблема на бумажном фоне: так выглядят широкая плитка и заставка.
void Wide(SKBitmap image, SKRect crop, string path, int width, int height, SKColor background, float fill)
{
    using var target = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var canvas = new SKCanvas(target);
    canvas.Clear(background);

    var available = Math.Min(width * fill, height * fill);
    var scale = available / Math.Max(crop.Width, crop.Height);
    var drawWidth = crop.Width * scale;
    var drawHeight = crop.Height * scale;
    var left = (width - drawWidth) / 2f;
    var top = (height - drawHeight) / 2f;

    using var emblemImage = new SKBitmap((int)crop.Width, (int)crop.Height);
    using (var emblemCanvas = new SKCanvas(emblemImage))
    {
        emblemCanvas.DrawBitmap(image, crop, new SKRect(0, 0, crop.Width, crop.Height));
    }

    canvas.DrawBitmap(
        emblemImage,
        new SKRect(0, 0, emblemImage.Width, emblemImage.Height),
        new SKRect(left, top, left + drawWidth, top + drawHeight));

    Save(target, path);
}

void Save(SKBitmap image, string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    using var stream = File.Create(path);
    data.SaveTo(stream);
    Console.WriteLine("  " + Path.GetFileName(path) + " (" + image.Width + "x" + image.Height + ")");
}
