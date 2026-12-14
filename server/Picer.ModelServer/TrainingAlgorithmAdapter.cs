namespace Picer.ModelServer;

/// Algorithm-neutral contract. The ModelServer can select another adapter
/// without changing the evidence protocol or the client.
public interface ITrainingAlgorithmAdapter
{
    string Id { get; }
    string ModelVersion { get; }
    string DisplayName { get; }
    bool IsAvailable { get; }
    bool Supports(string requestedType);
}

public sealed class PrototypeCalibrationAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "prototype-calibration";
    public string ModelVersion => "sface";
    public string DisplayName => "OpenCV SFace baseline";
    public bool IsAvailable => true;
    public bool Supports(string requestedType) =>
        string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

/// <summary>ArcFace adapter contract. The actual ONNX/engine is selected by the
/// platform deployment; absence of the configured file is reported explicitly.</summary>
public sealed class ArcFaceAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "arcface-prototype-calibration";
    public string ModelVersion => "arcface";
    public string DisplayName => "ArcFace high-accuracy candidate";
    public bool IsAvailable => TrainingModelPaths.Exists("PICER_ARCFACE_MODEL_PATH", "candidates", "arcface.onnx");
    public bool Supports(string requestedType) => string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

public sealed class AdaFaceAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "adaface-prototype-calibration";
    public string ModelVersion => "adaface";
    public string DisplayName => "AdaFace quality-aware candidate";
    public bool IsAvailable => TrainingModelPaths.Exists("PICER_ADAFACE_MODEL_PATH", "candidates", "adaface_ir_18.onnx");
    public bool Supports(string requestedType) => string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

/// <summary>InsightFace distribution adapter. It is kept separate from the
/// generic ArcFace adapter because detector/alignment and embedding versions
/// must be evaluated as one immutable stack.</summary>
public sealed class InsightFaceAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "insightface-arcface-prototype-calibration";
    public string ModelVersion => "insightface-arcface";
    public string DisplayName => "InsightFace ArcFace stack";
    public bool IsAvailable => TrainingModelPaths.Exists("PICER_INSIGHTFACE_MODEL_PATH", "insightface", "w600k_r50.onnx");
    public bool Supports(string requestedType) => string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

public sealed class ArcFacePaddleAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "arcface-paddle-prototype-calibration";
    public string ModelVersion => "arcface-paddle";
    public string DisplayName => "PaddlePaddle ArcFace";
    public bool IsAvailable => TrainingModelPaths.Exists("PICER_ARCFACE_PADDLE_MODEL_PATH", "candidates", "arcface_paddle.onnx");
    public bool Supports(string requestedType) => string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

public sealed class FaceXZooAdapter : ITrainingAlgorithmAdapter
{
    public string Id => "facex-zoo-prototype-calibration";
    public string ModelVersion => "facex-zoo";
    public string DisplayName => "FaceX-Zoo candidate";
    public bool IsAvailable => TrainingModelPaths.Exists("PICER_FACEX_ZOO_MODEL_PATH", "candidates", "facex_zoo.onnx");
    public bool Supports(string requestedType) => string.Equals(requestedType, Id, StringComparison.OrdinalIgnoreCase);
}

internal static class TrainingModelPaths
{
    public static bool Exists(string variable, string modelDirectory, string fileName)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(path)) return File.Exists(path);

        var root = Environment.GetEnvironmentVariable("PICER_VL_MODEL_ROOT");
        return !string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, "models", modelDirectory, fileName));
    }
}
