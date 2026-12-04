namespace Enver.API.Features.ContentModeration;

internal static class ModerationTaxonomyPolicy
{
    internal const string ModelVersion = "7.0";

    private static readonly IReadOnlyDictionary<(int Level, string Name), Label> Labels = BuildV7();

    internal static bool Supports(string? version) => version == ModelVersion;

    internal static bool TryClassify(int? level, string? name, string? parent, out bool blocked)
    {
        blocked = false;
        if (level is not int l || name is null || !Labels.TryGetValue((l, name), out var label) ||
            (parent is not null && parent != label.Parent)) return false;
        blocked = label.Category is "Explicit" or "Violence" or "Hate Symbols";
        return true;
    }

    private sealed record Label(string Category, string Parent);

    // AWS Rekognition moderation v7 taxonomy. Each entry stands on its own even when
    // MinConfidence suppresses the parent labels in the service response.
    private static Dictionary<(int, string), Label> BuildV7()
    {
        var map = new Dictionary<(int, string), Label>();
        var category = "";
        void Root(string name) { category = name; map.Add((1, name), new(name, "")); }
        void Child(string name, params string[] leaves)
        {
            map.Add((2, name), new(category, category));
            foreach (var leaf in leaves) map.Add((3, leaf), new(category, name));
        }

        Root("Explicit");
        Child("Explicit Nudity", "Exposed Male Genitalia", "Exposed Female Genitalia", "Exposed Buttocks or Anus", "Exposed Female Nipple");
        Child("Explicit Sexual Activity");
        Child("Sex Toys");
        Root("Non-Explicit Nudity of Intimate parts and Kissing");
        Child("Non-Explicit Nudity", "Bare Back", "Exposed Male Nipple", "Partially Exposed Buttocks", "Partially Exposed Female Breast", "Implied Nudity");
        Child("Obstructed Intimate Parts", "Obstructed Female Nipple", "Obstructed Male Genitalia");
        Child("Kissing on the Lips");
        Root("Swimwear or Underwear");
        Child("Female Swimwear or Underwear");
        Child("Male Swimwear or Underwear");
        Root("Violence");
        Child("Weapons");
        Child("Graphic Violence", "Weapon Violence", "Physical Violence", "Self-Harm", "Blood & Gore", "Explosions and Blasts");
        Root("Visually Disturbing");
        Child("Death and Emaciation", "Emaciated Bodies", "Corpses");
        Child("Crashes", "Air Crash");
        Root("Drugs & Tobacco");
        Child("Products", "Pills");
        Child("Drugs & Tobacco Paraphernalia & Use", "Smoking");
        Root("Alcohol");
        Child("Alcohol Use", "Drinking");
        Child("Alcoholic Beverages");
        Root("Rude Gestures");
        Child("Middle Finger");
        Root("Gambling");
        Root("Hate Symbols");
        Child("Nazi Party");
        Child("White Supremacy");
        Child("Extremist");
        return map;
    }
}
