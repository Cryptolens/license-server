namespace LicenseServer
{
    internal static class KeyLogStates
    {
        // Negative states belong to the offline server when the hosted API has no matching code.
        internal const short Success = -1;
        internal const short Denied = -2;
        internal const short Error = -3;
        internal const short Unknown = -4;

        // Positive states retain their meaning from the Devolens KeyController and DataController.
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

        internal static string DefaultEventName(short state, string device)
        {
            bool machineScope = !string.IsNullOrEmpty(device);
            switch (state)
            {
                case Activation:
                case ExistingMachine:
                case Floating:
                case FloatingOverdraft:
                case BlockedKey:
                case NodeLimitReached:
                case FloatingLimitReached:
                    return nameof(APIMethod.Activate);
                case Deactivated:
                case FloatingReleased:
                    return nameof(APIMethod.Deactivate);
                case CounterAdded:
                case CounterAddDenied:
                    return machineScope ? nameof(APIMethod.AddDataObjectToMachineCode) : nameof(APIMethod.AddDataObjectToKey);
                case CountersListed:
                    return machineScope ? nameof(APIMethod.ListDataObjectsToMachineCode) : nameof(APIMethod.ListDataObjectsToKey);
                case CounterIncreased:
                case CounterIncreaseDenied:
                    return machineScope ? nameof(APIMethod.IncrementIntValueToMachineCode) : nameof(APIMethod.IncrementIntValueToKey);
                case CounterDecreased:
                case CounterDecreaseDenied:
                    return machineScope ? nameof(APIMethod.DecrementIntValueToMachineCode) : nameof(APIMethod.DecrementIntValueToKey);
                default:
                    return null;
            }
        }
    }
}
