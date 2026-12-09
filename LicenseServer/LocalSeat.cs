using System;
using SKM.V3;

namespace LicenseServer
{
    internal sealed class FloatingDevice : ActivationData
    {
        internal bool IsOverdraft { get; set; }
    }

    internal sealed class LocalSeat
    {
        internal ActivationData Device { get; }
        internal DateTime? LastActiveUtc { get; }
        internal long? ReusableAtUnixSeconds { get; }
        internal string FloatingLeaseId { get; }

        internal LocalSeat(ActivationData device, DateTime? lastActiveUtc, long? reusableAtUnixSeconds = null, string floatingLeaseId = null)
        {
            Device = device;
            LastActiveUtc = lastActiveUtc;
            ReusableAtUnixSeconds = reusableAtUnixSeconds;
            FloatingLeaseId = floatingLeaseId;
        }
    }
}
