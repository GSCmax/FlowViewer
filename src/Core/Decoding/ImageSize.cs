using System.Text.Json.Serialization;

namespace FlowViewer.Core.Decoding;

public readonly record struct ImageSize(int Width, int Height)
{
    [JsonIgnore] public bool IsValid => Width > 0 && Height > 0;
    [JsonIgnore] public double AspectRatio => (double)Height / Width;
}

public interface IImageDecoder<out TImage>
{
    TImage Decode(Stream data, int targetWidth, CancellationToken cancellationToken);
    ImageSize ProbeSize(Stream data);
}
