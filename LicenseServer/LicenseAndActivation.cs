/**
 * Copyright (c) 2019 - 2021 Cryptolens AB
 * To use the license server, a separate subscription is needed. 
 * Pricing information can be found on the following page: https://cryptolens.io/products/license-server/
 * */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LicenseServer
{
    public struct LAKey : LAKeyBase
    {
        public int ProductId { get; set; }
        public string Key { get; set; }
        public int SignMethod { get; set; }
    }

    public struct LAKeyGeneral : LAKeyBase
    {
        public int ProductId { get; set; }
        public string Key { get; set; }
    }

    public interface LAKeyBase
    {
        int ProductId { get; set; }
        string Key { get; set; }
    }

    public class LAResult
    {
        internal string ActivationFileName { get; set; }
        internal string ActivationFilePath { get; set; }
        internal bool HasSignedAssignmentFields { get; set; }
        internal bool PublisherVerified { get; set; }
        internal string OfflinePublisherPayload { get; set; }
        internal string OnlinePublisherPayload { get; set; }
        internal string OnlineClaimsHash { get; set; }
        internal List<CounterResetRule> ResetRules { get; set; } = new List<CounterResetRule>();
        internal int? SignedMachineLimit { get; set; }
        internal bool HasSignedDeviceList { get; set; }

        public SKM.V3.LicenseKey LicenseKey { get; set; }

        public string Response { get; set; }

        public DateTime SignDate { get; set; }
    }
}
