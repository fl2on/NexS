namespace NexS;

internal static class UiLang
{
    // History can contain entries saved under either display language.
    internal static bool Blocked(string action) => action.StartsWith("bloqueado") || action.StartsWith("apartado")
        || action.StartsWith("blocked") || action.StartsWith("quarantined");
    internal static bool Undone(string action) => action.EndsWith("por ti") || action.EndsWith("by you");
    internal static bool English => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
    internal static string Pick(string spanish, string english) => English ? english : spanish;
}
