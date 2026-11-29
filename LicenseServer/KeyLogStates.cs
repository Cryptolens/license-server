namespace LicenseServer
{
    // These values are the KeyLog.State codes emitted by Devolens KeyController and DataController.
    internal static class KeyLogStates
    {
        internal const short Activation = 2010;
        internal const short ExistingMachine = 2011;
        internal const short Floating = 2014;
        internal const short FloatingOverdraft = 2015;
        internal const short BlockedKey = 2020;
        internal const short NodeLimitReached = 2022;
        internal const short FloatingLimitReached = 2024;
        internal const short Deactivated = 6010;
        internal const short FloatingReleased = 6011;
        internal const short CounterAdded = 8011;
        internal const short CountersListed = 8013;
        internal const short CounterIncreased = 8014;
        internal const short CounterDecreased = 8015;
        internal const short CounterAddDenied = 8021;
        internal const short CounterIncreaseDenied = 8024;
        internal const short CounterDecreaseDenied = 8025;
    }
}
