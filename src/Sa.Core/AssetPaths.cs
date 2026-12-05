namespace Cloakwing;

/// <summary>
/// Resolves bundled asset paths (models, vocab, tessdata, labels) relative to the application base
/// directory. The MSIX/MSI and dev builds copy these from the repo's <c>models/</c> and
/// <c>tessdata/</c> folders into the output so the app is fully offline after install.
/// </summary>
public static class AssetPaths
{
    public static string BertNerInt8Onnx =>
        Path.Combine(AppContext.BaseDirectory, "models", "bert-ner", "bert-ner-int8.onnx");

    public static string BertNerVocab =>
        Path.Combine(AppContext.BaseDirectory, "models", "bert-ner", "vocab.txt");

    public static string BertNerLabels =>
        Path.Combine(AppContext.BaseDirectory, "models", "bert-ner", "labels.json");

    public static string TessdataDirectory =>
        Path.Combine(AppContext.BaseDirectory, "tessdata");
}
