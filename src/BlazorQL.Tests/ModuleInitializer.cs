public static class ModuleInitializer
{
    [ModuleInitializer]
    public static void Initialize()
    {
        VerifierSettings.AddExtraSettings(_ => _.OmitTrailingIndentSpace = true);
        VerifyBunit.Initialize();
        VerifierSettings.SortPropertiesAlphabetically();
    }
}
