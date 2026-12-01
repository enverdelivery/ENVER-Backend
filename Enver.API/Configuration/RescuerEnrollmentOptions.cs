using System.Globalization;
using Enver.API.Features.Users.Validation;

namespace Enver.API.Configuration;

internal sealed record RescuerEnrollmentOptions
{
    internal const string SectionName = "RescuerEnrollment";
    public bool Enabled { get; init; }
    public string? RulesVersion { get; init; }
    public string? PolicyVersion { get; init; }
    public int? MaxAttempts { get; init; }
    public int? WindowMinutes { get; init; }

    internal static RescuerEnrollmentOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!configuration.GetChildren().Any(s => s.Key.Equals(SectionName, StringComparison.OrdinalIgnoreCase))) return new();

        const string invalid = "RescuerEnrollment: configuración inválida.";
        string[] allowed = [nameof(Enabled), nameof(RulesVersion), nameof(PolicyVersion), nameof(MaxAttempts), nameof(WindowMinutes)];
        var children = section.GetChildren().ToArray();
        // Some providers emit an empty parent marker for a section with children.
        if (!string.IsNullOrEmpty(section.Value) || children.Any(c => !allowed.Contains(c.Key, StringComparer.OrdinalIgnoreCase) || c.GetChildren().Any()) ||
            !bool.TryParse(section[nameof(Enabled)], out var enabled))
            throw new InvalidOperationException(invalid);
        if (!enabled && children.Length == 1) return new();

        var rules = section[nameof(RulesVersion)];
        var policy = section[nameof(PolicyVersion)];
        if (!RescuerEnrollmentInput.IsVersion(rules) || !RescuerEnrollmentInput.IsVersion(policy) ||
            !int.TryParse(section[nameof(MaxAttempts)], NumberStyles.None, CultureInfo.InvariantCulture, out var maxAttempts) || maxAttempts < 1 ||
            !int.TryParse(section[nameof(WindowMinutes)], NumberStyles.None, CultureInfo.InvariantCulture, out var window) || window is < 1 or > 1440)
            throw new InvalidOperationException(invalid);
        return new() { Enabled = enabled, RulesVersion = rules, PolicyVersion = policy, MaxAttempts = maxAttempts, WindowMinutes = window };
    }
}
