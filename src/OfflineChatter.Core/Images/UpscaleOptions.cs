namespace OfflineChatter.Core.Images;

/// <summary>Real-ESRGAN photo weights are native 4×. The lightweight illustration model also has native 2× weights.</summary>
public sealed record UpscaleOptions(int Scale, bool Illustration = false)
{
    public int NativeScale => Illustration ? Scale : 4;
    public string Model => Illustration ? "realesr-animevideov3" : "realesrgan-x4plus";

    // Bound the intermediate RGBA image as well as the final output, including on 32-bit processes.
    public bool CanProcess(int width, int height) =>
        Scale is 2 or 4 && width is >= 1 and <= 8192 && height is >= 1 and <= 8192 &&
        width * NativeScale <= 16384 && height * NativeScale <= 16384 &&
        (long)width * height * NativeScale * NativeScale <= 64L * 1024 * 1024;
}
