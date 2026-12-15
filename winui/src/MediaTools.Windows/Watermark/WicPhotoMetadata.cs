#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace MediaTools.Windows.Watermark;

internal static class WicPhotoMetadata
{
    private static readonly string[] Tags = BuildTags();

    private static string[] BuildTags()
    {
        int[] camera = [270, 271, 272, 305, 306, 315, 33432];
        int[] exif = [33434, 33437, 34850, 34855, 34864, 34865, 34866, 34867, 36864, 36867, 36868,
            36880, 36881, 36882, 37377, 37378, 37379, 37380, 37381, 37382, 37383, 37384, 37385, 37386,
            37510, 37520, 37521, 37522, 40960, 41483, 41486, 41487, 41488, 41495, 41728, 41729, 41985,
            41986, 41987, 41988, 41989, 41990, 41991, 41992, 41993, 41994, 41996, 42016, 42032, 42033,
            42034, 42035, 42036, 42037];
        return camera.Select(tag => $"/{{ushort={tag}}}")
            .Concat(exif.Select(tag => $"/exif/{{ushort={tag}}}"))
            .Concat(Enumerable.Range(0, 32).Select(tag => $"/gps/{{ushort={tag}}}"))
            .ToArray();
    }

    internal static async Task CopyAsync(BitmapDecoder decoder, BitmapEncoder encoder, Guid codec)
    {
        var source = decoder.DecoderInformation.CodecId;
        string? from = source == BitmapDecoder.JpegDecoderId ? "/app1/ifd" : source == BitmapDecoder.TiffDecoderId ? "/ifd" : null;
        string? to = codec == BitmapEncoder.JpegEncoderId ? "/app1/ifd" : codec == BitmapEncoder.TiffEncoderId ? "/ifd" : null;
        if (from is null || to is null) return;
        var data = await decoder.BitmapProperties.GetPropertiesAsync(Tags.Select(tag => from + tag));
        var properties = new BitmapPropertySet();
        foreach (var pair in data)
            if (pair.Value.Value is not null) properties[to + pair.Key[from.Length..]] = pair.Value;
        if (properties.Count != 0) await encoder.BitmapProperties.SetPropertiesAsync(properties);
    }
}
