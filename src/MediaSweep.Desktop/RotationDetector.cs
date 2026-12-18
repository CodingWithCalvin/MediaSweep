using System.IO;
using ImageMagick;
using Microsoft.ML.OnnxRuntime;

namespace MediaSweep.Desktop;

/// <summary>Four-way photo orientation, after the same EXIF transform used in the preview.</summary>
internal sealed class RotationDetector : IDisposable
{
    public const string Name = "TinyLens · Photo orientation";
    public const string CacheVersion = "rotation-dfe36fa8-v1";
    private const int Side = 224;
    private const int Plane = Side * Side;
    private const float MinimumScore = .65f;
    private static readonly VisionFinding NoRotation = new(false, "No clear rotation needed.");
    private readonly InferenceSession _session;
    private readonly float[] _pixels = new float[Plane * 3];

    public RotationDetector(int workers)
    {
        using var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(workers, 1, 4) };
        _session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "image-orientation-small.onnx"), options);
    }

    public void Dispose() => _session.Dispose();

    public VisionFinding Inspect(byte[] preview)
    {
        using var image = new MagickImage(preview);
        image.ColorSpace = ColorSpace.sRGB;
        image.Resize(Side, Side);
        var prediction = Predict(image);
        if (prediction.Turns == 0 || prediction.Score < MinimumScore) return NoRotation;

        // The class is the clockwise rotation of the input, so undo it counterclockwise.
        // Check the proposed fix in memory to suppress unstable guesses on ambiguous scenes.
        image.Rotate(-90 * prediction.Turns);
        image.ResetPage();
        var corrected = Predict(image);
        return Suggest(prediction.Turns, prediction.Score, corrected.Turns, corrected.Score);
    }

    internal static VisionFinding Suggest(int turns, float score, int correctedTurns, float correctedScore)
    {
        if (turns is < 1 or > 3 || correctedTurns != 0 ||
            !(score >= MinimumScore && correctedScore >= MinimumScore)) return NoRotation;
        var (tilt, edge, fix) = turns switch
        {
            1 => ("sideways", "right", "90° counterclockwise"),
            2 => ("upside down", "bottom", "180°"),
            _ => ("sideways", "left", "90° clockwise")
        };
        return new(true, $"The photo appears {tilt}. The model puts the top of the scene at the {edge} edge. " +
            $"Rotate {fix}. The corrected preview scored {correctedScore:P0} for upright.");
    }

    private (int Turns, float Score) Predict(MagickImage image)
    {
        // TinyLens expects RGB in [0,1], planar channels, and centered gray padding.
        var rgb = image.ToByteArray(MagickFormat.Rgb);
        int width = (int)image.Width, height = (int)image.Height;
        int left = (Side - width) / 2, top = (Side - height) / 2;
        Array.Fill(_pixels, 128f / 255);
        for (int y = 0, src = 0; y < height; y++)
        {
            int dest = (top + y) * Side + left;
            for (int x = 0; x < width; x++, dest++)
            {
                _pixels[dest] = rgb[src++] / 255f;
                _pixels[dest + Plane] = rgb[src++] / 255f;
                _pixels[dest + 2 * Plane] = rgb[src++] / 255f;
            }
        }
        using var input = OrtValue.CreateTensorValueFromMemory(_pixels, new long[] { 1, 3, Side, Side });
        using var options = new RunOptions();
        using var output = _session.Run(options, new Dictionary<string, OrtValue> { ["pixel_values"] = input }, _session.OutputNames);
        var scores = output.First().GetTensorDataAsSpan<float>();
        if (scores.Length != 4) throw new InvalidDataException("Unexpected rotation model output.");
        int best = 0;
        for (int i = 1; i < scores.Length; i++)
            if (scores[i] > scores[best]) best = i;
        return (best, scores[best]);
    }
}
