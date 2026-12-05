namespace Cloakwing.Detection;

/// <summary>
/// A name detector that works through a text in steps (the language model in Sa.Ml). The core
/// only knows this interface, so it carries no native code and also runs without a model.
/// </summary>
public interface INameDetector : IDetector
{
    /// <summary>Upper bound on one <see cref="IDetector.Detect"/> run.</summary>
    TimeSpan Budget { get; set; }
    /// <summary>Share of the last text that was analysed (1.0 = all of it).</summary>
    double LastCoverage { get; }
    /// <summary>Where the last run stopped (the text length when it finished).</summary>
    int LastNext { get; }
    /// <summary>Continue from <paramref name="from"/> for about <paramref name="budget"/>.</summary>
    List<DetectionHit> DetectFrom(string text, int from, TimeSpan budget, out int next);
}
