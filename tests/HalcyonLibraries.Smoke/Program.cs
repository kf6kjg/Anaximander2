using Chattel;
using ChattelAssetTools;
using InWorldz.Data.Assets.Stratus;
using System.Reflection;

if (args.Length != 1) throw new ArgumentException("Pass the synthetic texture.jp2 fixture path.");
var directory = Directory.CreateTempSubdirectory("anax-bridge-smoke-");
try
{
    var bytes = File.ReadAllBytes(args[0]);
    var config = new ChattelConfiguration(directory.FullName);
    var asset = new StratusAsset
    {
        Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Type = 0,
        Name = "synthetic JPEG2000", Description = "CC0 baseline fixture",
        CreateTime = new DateTime(2026, 11, 13, 0, 0, 0, DateTimeKind.Utc), Data = bytes
    };
    await new ChattelWriter(config).PutAssetAsync(asset);
    var loaded = await new ChattelReader(config).GetAssetAsync(asset.Id)
        ?? throw new InvalidOperationException("Chattel local round trip returned null.");
    if (!loaded.Data.SequenceEqual(bytes)) throw new InvalidOperationException("Chattel changed fixture bytes.");
    using var image = loaded.ToImage() ?? throw new InvalidOperationException("JPEG2000 decode returned null.");
    if (image.Width != 8 || image.Height != 8) throw new InvalidOperationException("Decoded dimensions differ.");
    for (var y = 0; y < 8; y++)
    for (var x = 0; x < 8; x++)
    {
        var pixel = image.GetPixel(x, y);
        var expected = x * 16 + y * 8;
        if (pixel.Red != expected || pixel.Green != expected || pixel.Blue != expected || pixel.Alpha != 255)
            throw new InvalidOperationException($"Decoded pixel mismatch at {x},{y}: {pixel}.");
    }
    foreach (var pair in new[] { ("Chattel", "3.0.0.0"), ("Chattel-AssetTools", "3.0.0.0"), ("Halcyon.Whip.Client", "2.1.0.0") })
        if (Assembly.Load(pair.Item1).GetName().Version?.ToString() != pair.Item2)
            throw new InvalidOperationException($"Wrong assembly identity: {pair.Item1}");
    Console.WriteLine("PASS: Chattel persisted/read fixture; AssetTools decoded all 64 lossless JP2 pixels; three assembly identities verified.");
}
finally
{
    directory.Delete(true);
}
