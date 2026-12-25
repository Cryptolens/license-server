/**
 * Copyright (c) 2019 - 2023 Cryptolens AB
 * To use the license server, a separate subscription is needed. 
 * Pricing information can be found on the following page: https://cryptolens.io/products/license-server/
 * */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SKM.V3;
using SKM.V3.Models;

using System.Collections.Concurrent;
using System.Web;

using MessagePack;
using System.ComponentModel;

namespace LicenseServer
{
    public class Helpers
    {
        internal static int ParseSignMethod(string value)
        {
            if (value == "StringSign") return 1;

            return int.TryParse(value, out var method) ? method : 0;
        }

        public static string ProcessActivateRequest(byte[] stream, Dictionary<LAKey, LAResult> licenseCache, int cacheLength, HttpWebRequest newRequest, HttpListenerContext context, ConcurrentDictionary<LAKey, string> keysToUpdate, bool attemptToRefresh, bool localFloatingServer, FloatingLeaseStore floatingLeases, APIMethod method = APIMethod.Unknown)
        {
            return ProcessActivateRequest(stream, licenseCache, cacheLength, newRequest, context, keysToUpdate, attemptToRefresh,
                localFloatingServer, floatingLeases, method, null);
        }

        internal static string ProcessActivateRequest(byte[] stream, Dictionary<LAKey, LAResult> licenseCache, int cacheLength, HttpWebRequest newRequest, HttpListenerContext context, ConcurrentDictionary<LAKey, string> keysToUpdate, bool attemptToRefresh, bool localFloatingServer, FloatingLeaseStore floatingLeases, APIMethod method, ActivityEvent activity)
        {
            string bodyParams = System.Text.Encoding.Default.GetString(stream);
            var nvc = HttpUtility.ParseQueryString(bodyParams);

            int productId = -1;
            int.TryParse(nvc.Get("ProductId"), out productId);
            int signMethod = ParseSignMethod(nvc.Get("SignMethod"));

            var licenseKey = nvc.Get("Key");
            var machineCode = nvc.Get("MachineCode");
            var friendlyName = nvc.Get("FriendlyName");
            int floatingTimeInterval = -1;
            int.TryParse(nvc.Get("FloatingTimeInterval"), out floatingTimeInterval);

            activity = activity ?? ActivityEvent.Request(method, nvc);
            activity.LocalFloating = localFloatingServer;
            var lookup = new LAKey { ProductId = productId, Key = licenseKey, SignMethod = signMethod };
            if (licenseCache.TryGetValue(lookup, out var loaded)) activity.File = loaded;

            void Reply(string response)
            {
                ReturnResponse(response, context, activity);
            }

            void ReplyFromCache(string response)
            {
                if (method == APIMethod.Activate && floatingTimeInterval <= 0 &&
                    !string.IsNullOrWhiteSpace(machineCode) && !NodeLockedAssignments.IsFloating(machineCode))
                    activity.SuccessState = KeyLogStates.ExistingMachine;

                Reply(response);
            }

            var named = Program.NamedAssignments;
            var identity = new LAKeyGeneral { ProductId = productId, Key = licenseKey };
            var managedFile = Program.LocalFiles?.Manages(identity) == true;
            var onlineTrust = attemptToRefresh ? Program.OnlineTrust : null;
            var requestedFormat = nvc.Get("LicenseFormat");
            if (Program.LocalOnly && !localFloatingServer && named == null)
            {
                if (Program.OfflineTrust != null)
                {
                    if (!string.Equals(requestedFormat, LocalSigningPolicy.Format, StringComparison.Ordinal))
                    {
                        Reply(ErrorResponse("Offline ML-DSA verification requires LicenseFormat=MLDsaV1."));
                        return null;
                    }

                    // ML-DSA imports always use the platform-independent cache slot.
                    lookup.SignMethod = 1;
                }
                else if (!string.IsNullOrEmpty(requestedFormat) || !Program.LocalSigning.RsaEnabled)
                {
                    Reply(ErrorResponse("This offline configuration requires RSA verification."));
                    return null;
                }

                var interval = nvc.Get("FloatingTimeInterval");
                if (!string.IsNullOrEmpty(interval) && (!int.TryParse(interval, out var seconds) || seconds != 0))
                {
                    Reply(ErrorResponse("Offline verification cannot issue floating licenses."));
                    return null;
                }

                if (!managedFile || !licenseCache.TryGetValue(lookup, out var file) ||
                    !Program.LocalFiles.CanReturnPublisherResponse(file, method, machineCode, DateTimeOffset.UtcNow))
                {
                    Reply(ErrorResponse("Import a current signed license file. Activation requires an active license listing this device."));
                    return null;
                }

                activity.File = file;
                ReplyFromCache(file.Response);
                return null;
            }

            bool localFloatingRequest = localFloatingServer && (method == APIMethod.GetKey || floatingTimeInterval > 0);
            if (onlineTrust != null && !managedFile && named == null && !localFloatingRequest &&
                string.Equals(requestedFormat, LocalSigningPolicy.Format, StringComparison.Ordinal))
            {
                var response = onlineTrust.Relay(newRequest, stream, nvc, identity, out var fromCache);
                activity.Source = fromCache ? "local" : "forwarded";
                if (fromCache)
                    ReplyFromCache(response);
                else
                    Reply(response);

                return null;
            }

            var signingError = Program.LocalSigning.ValidateRequest(requestedFormat, out var useMlDsa);
            if (signingError == null && (useMlDsa || Program.LocalOnly) &&
                ((named == null && !localFloatingRequest) ||
                    (method == APIMethod.Activate && floatingTimeInterval > 0 && !localFloatingServer)))
            {
                signingError = "The requested response requires a locally managed license.";
            }

            if (signingError != null)
            {
                Reply(ErrorResponse(signingError));
                return signingError;
            }

            if (useMlDsa)
            {
                signMethod = 1;
            }

            Func<string, string> mlDsaSigner = useMlDsa ? Program.LocalSigning.Sign : (Func<string, string>)null;
            LAResult result = null;

            var key = new LAKey { Key = licenseKey, ProductId = productId, SignMethod = signMethod };

            var keyAlt = new LAKey { Key = licenseKey, ProductId = productId, SignMethod = Math.Abs(signMethod-1) };

            if (Program.LocalOnly && !managedFile)
            {
                Reply(ErrorResponse("This license is not loaded. Import its signed license file on this server."));
                return null;
            }

            if (managedFile)
            {
                if (!licenseCache.TryGetValue(key, out result) && !licenseCache.TryGetValue(keyAlt, out result))
                {
                    const string message = "This license is no longer loaded on this server.";
                    Reply(ErrorResponse(message));
                    return message;
                }
                bool uploaded = Program.LocalFiles.IsUploaded(identity);
                if (uploaded && !Program.LocalFiles.CanUseUpload(result))
                {
                    const string message = "The signed configuration or uploaded license needs renewal.";
                    Reply(ErrorResponse(message));
                    return message;
                }
                if (uploaded && localFloatingServer && (method == APIMethod.GetKey || floatingTimeInterval > 0)
                    && (!result.HasSignedAssignmentFields || result.LicenseKey.MaxNoOfMachines < 0))
                {
                    const string message = "Local signing requires a signed device list and machine limit.";
                    Reply(ErrorResponse(message));
                    return message;
                }
                if ((!attemptToRefresh || (localFloatingServer && (method == APIMethod.GetKey || floatingTimeInterval > 0)))
                    && (DateTime.UtcNow - result.SignDate).TotalDays >= cacheLength && cacheLength > 0)
                {
                    const string message = "The loaded license file needs a current publisher signature.";
                    Reply(ErrorResponse(message));
                    return message;
                }
            }

            if (onlineTrust != null && useMlDsa && !managedFile)
            {
                // Refresh with GetKey so assigning a local seat does not activate a device in the hosted API.
                var error = onlineTrust.Refresh(newRequest, nvc, identity, out result, recordUnusableLicense: named != null);
                if (error == null)
                    error = named?.SetOnlinePublisherLicense(identity, result);
                if (error != null)
                {
                    named?.SetOnlinePublisherLicense(identity, null);
                    Reply(ErrorResponse(error));
                    return error;
                }
            }

            if (named != null)
            {
                string error = null;
                if (signMethod != 1) error = "SignMethod=1 is required for locally managed licenses.";
                if (error == null && method == APIMethod.Activate && floatingTimeInterval > 0 && !localFloatingServer)
                    error = "Local floating licensing is disabled.";
                if (error != null)
                {
                    Reply(ErrorResponse(error));
                    return error;
                }

                if (method == APIMethod.GetKey || floatingTimeInterval <= 0)
                {
                    var response = named.SignedResponse(identity, method == APIMethod.GetKey, machineCode,
                        localFloatingServer ? floatingLeases : null, activity, mlDsaSigner);
                    Reply(response);
                    return null;
                }

                error = named.CheckLicense(identity, out result, activity);
                if (error != null)
                {
                    Reply(ErrorResponse(error));
                    return error;
                }
            }

            if ((method == APIMethod.GetKey || floatingTimeInterval > 0) && localFloatingServer)
            {
                if (signMethod == 0)
                {
                    var error = JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = "License server error: SignMethod=1 is needed to use floating licensing offline." });
                    Reply(error);
                    return $"SignMethod was not set to 1 for '{licenseKey}', which is needed to continue with the floating activation.";
                }

                if(Program.ConfigurationExpires != null && Program.ConfigurationExpires < DateTimeOffset.UtcNow)
                {
                    const string message = "The License Server configuration has expired. Ask the software publisher for a new configuration.";
                    Reply(ErrorResponse(message));
                    return message;
                }

                //floating license

                if (result == null && !licenseCache.TryGetValue(key, out result) && !licenseCache.TryGetValue(keyAlt, out result))
                {
                    var error = JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = "License server error: could not find the license file (floating license)." });
                    Reply(error);
                    return $"Could not find the license file for '{licenseKey}' to continue with the floating activation.";
                }

                if ((useMlDsa || Program.OfflineTrust != null) && (!result.HasSignedAssignmentFields ||
                    (DateTime.UtcNow - result.SignDate).TotalDays >= Program.MlDsaPublisherCacheDays))
                {
                    const string message = "MLDsaV1 requires a current publisher signature covering the device list and machine limit.";
                    Reply(ErrorResponse(message));
                    return message;
                }

                if (Program.LocalOnly && (!result.PublisherVerified || !result.HasSignedAssignmentFields ||
                    (Program.OfflineTrust != null && result.OfflinePublisherPayload == null) ||
                    result.LicenseKey.Block || result.LicenseKey.Expires <= DateTime.UtcNow))
                {
                    const string message = "A current, unblocked license with a signed device list and machine limit is required.";
                    Reply(ErrorResponse(message));
                    return message;
                }

                if (method == APIMethod.GetKey)
                {
                    var activeMachines = floatingLeases.GetActive(productId, licenseKey);
                    Reply(SignFloatingResponse(result, null, null, activeMachines, mlDsaSigner));
                    return $"Floating license {licenseKey} returned successfully using a GetKey request. The data from the local license server is used.";
                }

                activity.File = result;
                var endpoint = context.Request.RemoteEndPoint.ToString();
                if (result.LicenseKey.MaxNoOfMachines > 0 || !string.IsNullOrWhiteSpace(machineCode))
                {
                    if (string.IsNullOrWhiteSpace(machineCode))
                    {
                        Reply(JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = "MachineCode is required for a floating seat." }));
                        return "A floating activation was missing its machine code.";
                    }

                    var response = floatingLeases.TryGrant(productId, licenseKey, machineCode, friendlyName,
                        endpoint, floatingTimeInterval, result.LicenseKey.MaxNoOfMachines,
                        activation => SignFloatingResponse(result, activation, machineCode, null, mlDsaSigner), activity.MaxOverdraft ?? 0, activity,
                        (connection, transaction) =>
                        {
                            if (Program.LocalFiles != null && !Program.LocalFiles.IsCurrent(transaction, identity, result))
                                return "The loaded license has changed. Use the current license file.";
                            return named?.CheckLicense(connection, transaction, identity, out _, false, activity);
                        });

                    if (response == null)
                    {
                        var error = JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = "Cannot activate the new device as the limit has been reached." });
                        Reply(error);
                        return $"The limit of the number of concurrent devices for '{licenseKey}' was reached. Activation failed.";
                    }

                    Reply(response);
                }
                else
                {
                    // An unlimited request may omit its machine code. It has no identifiable user or device to track.
                    var now = DateTime.UtcNow;
                    var activation = new ActivationData { Mid = machineCode, Time = now, FloatingExpires = now.AddSeconds(floatingTimeInterval), FriendlyName = friendlyName, IP = endpoint };
                    activity.LeaseExpiry = ToUnixTimestamp(activation.FloatingExpires.Value);
                    activity.SuccessState = KeyLogStates.Activation;
                    Reply(SignFloatingResponse(result, activation, machineCode, null, mlDsaSigner));
                }

                return activity.LicenseValidationFailed ? $"The floating activation for '{licenseKey}' failed license validation."
                    : $"Floating license {licenseKey} returned successfully.";
            }
            else if (managedFile)
            {
                // A manually supplied file stays authoritative and never becomes a disk-cache response.
                if (attemptToRefresh && !Program.LocalFiles.IsUploaded(identity))
                {
                    try { ForwardRequest(stream, newRequest, context, activity); return null; }
                    catch (WebException) { activity.Source = "local"; }
                }
                if (cacheLength > 0 && licenseCache.TryGetValue(key, out var file) && (DateTime.UtcNow - file.SignDate).TotalDays < cacheLength
                    && (method == APIMethod.GetKey || (!string.IsNullOrWhiteSpace(machineCode)
                        && file.LicenseKey.ActivatedMachines?.Any(device => device?.Mid == machineCode) == true)))
                    ReplyFromCache(file.Response);
                else
                    Reply(ErrorResponse("The loaded license file does not authorize this request or signing format."));
                return null;
            }
            else if (Program.RsaProxy == null && licenseCache.TryGetValue(key, out result) &&
                (method == APIMethod.GetKey || result?.LicenseKey?.ActivatedMachines?.Any(x => x.Mid == machineCode) == true) && cacheLength > 0)
            {
                TimeSpan ts = DateTime.UtcNow - result.SignDate;
                if (ts.Days >= cacheLength || attemptToRefresh)
                {
                    // need to obtain new license

                    try
                    {
                        result.Response = ForwardRequest(stream, newRequest, context, activity);
                    }
                    catch (Exception ex) 
                    { 
                        if(ts.Days >= cacheLength)
                        {
                            Program.Activity?.TryRecord(activity, KeyLogStates.Error);
                            Reply(ErrorResponse("The hosted server could not refresh the expired cached license."));
                            if(method == APIMethod.GetKey)
                                return $"Could not retrieve an updated license '{licenseKey}'.";
                            else
                                return $"Could not retrieve an updated license '{licenseKey}' and machine code '{machineCode}'.";

                        }
                        else if (attemptToRefresh)
                        {
                            activity.Source = "local";
                            ReplyFromCache(result.Response);

                            if(method == APIMethod.GetKey)
                                return $"Retrieved cached version of the license '{licenseKey}'.";
                            else
                                return $"Retrieved cached version of the license '{licenseKey}' and machine code '{machineCode}'.";
                        }
                    }


                    if (signMethod == 1)
                    {
                        var resultObject = JsonConvert.DeserializeObject<RawResponse>(result.Response);
                        var license2 = JsonConvert.DeserializeObject<LicenseKeyPI>(System.Text.UTF8Encoding.UTF8.GetString(Convert.FromBase64String(resultObject.LicenseKey))).ToLicenseKey();
                        result.SignDate = license2.SignDate;
                        result.LicenseKey = license2;
                    }
                    else
                    {
                        var resultObject = JsonConvert.DeserializeObject<KeyInfoResult>(result.Response);
                        result.SignDate = resultObject.LicenseKey.SignDate;
                        result.LicenseKey = resultObject.LicenseKey;
                    }

                    result.ActivationFileName = null;
                    keysToUpdate.AddOrUpdate(key, x => result.Response, (x, y) => result.Response);

                    if (method == APIMethod.GetKey)
                        return $"Cache updated for license '{licenseKey}'.";
                    else
                        return $"Cache updated for license '{licenseKey}' and machine code '{machineCode}'.";

                }
                else
                {
                    ReplyFromCache(result.Response);
                    if (method == APIMethod.GetKey)
                        return $"Retrieved cached version of the license '{licenseKey}'.";
                    else
                        return $"Retrieved cached version of the license '{licenseKey}' and machine code '{machineCode}'.";
                }
            }
            else
            {
                result = new LAResult();

                try
                {
                    if (Program.RsaProxy != null)
                    {
                        activity.Source = "forwarded";
                        var response = Program.RsaProxy.Relay(newRequest, stream, nvc, identity, out var fromCache,
                            () => Encoding.UTF8.GetString(FetchUpstream(stream, newRequest, context)),
                            (verifiedKey, verified) =>
                            {
                                // Keep the latest license visible on the admin page. Only the
                                // request-specific SQLite entry can answer an outage request.
                                licenseCache[verifiedKey] = verified;
                                if (method == APIMethod.Activate) activity.ObserveForwardedActivation(verified);
                            });
                        if (fromCache)
                        {
                            activity.Source = "local";
                            ReplyFromCache(response);
                        }
                        else
                            Reply(response);

                        return null;
                    }

                    result.Response = ForwardRequest(stream, newRequest, context, activity);
                }
                catch (WebException ex)
                {
                    try
                    {
                        var output = ReadToByteArray(ex.Response.GetResponseStream());

                        Program.Activity?.TryRecord(activity, ActivityLog.ResponseState(Encoding.UTF8.GetString(output)));
                        context.Response.OutputStream.Write(output, 0, output.Length);
                        context.Response.KeepAlive = false;
                        context.Response.Close();

                        return $"Could not contact the server (api.cryptolens.io:443) for license '{licenseKey}' and machine code '{machineCode}'. Error message {ex?.Message}.";
                    }
                    catch (Exception ex2)
                    {
                        Reply(ErrorResponse("Could not reach Devolens (api.cryptolens.io:443)."));
                        return $"Could not contact the server (api.cryptolens.io:443) for license '{licenseKey}' and machine code '{machineCode}'. Error message {ex2?.Message} and stack trace {ex2?.StackTrace}";
                    }
                }
                catch (Exception ex)
                {
                    Reply(ErrorResponse("Could not reach Devolens (api.cryptolens.io:443)."));
                    return $"Could not contact the server (api.cryptolens.io:443) for license '{licenseKey}' and machine code '{machineCode}'. Error message {ex?.Message} and stack trace {ex?.StackTrace}";
                }

                if (cacheLength > 0)
                {
                    if (signMethod == 1)
                    {
                        var resultObject = JsonConvert.DeserializeObject<RawResponse>(result.Response);

                        if(!SKM.V3.Methods.Helpers.IsSuccessful(resultObject))
                        {
                            return $"The error '{resultObject?.Message}' was received from the server for license '{licenseKey}' and machine code '{machineCode}'. The method {method} was used. Read more at https://help.cryptolens.io/faq/index#troubleshooting-api-errors.";
                        }

                        var license2 = JsonConvert.DeserializeObject<LicenseKeyPI>(System.Text.UTF8Encoding.UTF8.GetString(Convert.FromBase64String(resultObject.LicenseKey))).ToLicenseKey();
                        result.SignDate = license2.SignDate;
                        result.LicenseKey = license2;
                    }
                    else
                    {
                        var resultObject = JsonConvert.DeserializeObject<KeyInfoResult>(result.Response);
                        result.SignDate = resultObject.LicenseKey.SignDate;
                        result.LicenseKey = resultObject.LicenseKey;
                    }

                    if(licenseCache.ContainsKey(key))
                    {
                        licenseCache[key] = result;
                    }
                    else
                    {
                        licenseCache.Add(key, result);
                    }

                    keysToUpdate.AddOrUpdate(key, x => result.Response, (x, y) => result.Response);

                    return $"Added to the cache the license '{licenseKey}' and machine code '{machineCode}'.";
                }

                return null;
            }
        }

        public static void FloatingResult(LAResult result, ActivationData activation, string machineCode, HttpListenerContext context, int signmetod = 1, List<ActivationData> activations = null)
        {
            if (signmetod == 1)
            {
                ReturnResponse(SignFloatingResponse(result, activation, machineCode, activations), context);
            }
        }

        private static string SignFloatingResponse(LAResult result, ActivationData activation, string machineCode,
            List<ActivationData> activations, Func<string, string> mlDsaSigner = null)
        {
            var machines = activations ?? new List<ActivationData> { activation };
            return SignLocalResponse(result, machines.Select(FloatingResponseDevice).ToList(), Program.RSAServerKey, mlDsaSigner);
        }

        internal static ActivationDataPIV3 FloatingResponseDevice(ActivationData device) => new ActivationDataPIV3
        {
            Mid = (device is FloatingDevice lease && lease.IsOverdraft ? "floating-overdraft:" : "floating:") + device.Mid, FriendlyName = device.FriendlyName, IP = device.IP,
            Time = ToUnixTimestamp(device.Time.Value), FloatingExpires = ToUnixTimestamp(device.FloatingExpires.Value)
        };

        internal static string ErrorResponse(string message) =>
            JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = message });

        internal static string SignLocalResponse(LAResult result, List<ActivationDataPIV3> machines, string signingKey,
            Func<string, string> mlDsaSigner = null)
        {
            var verifiedPayload = result.OfflinePublisherPayload ?? result.OnlinePublisherPayload;
            if (verifiedPayload != null || result.LicenseKey.RawResponse != null)
            {
                var publisherJson = verifiedPayload ??
                    Encoding.UTF8.GetString(Convert.FromBase64String(result.LicenseKey.RawResponse.LicenseKey));
                var payload = JsonConvert.DeserializeObject<JObject>(publisherJson,
                    new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                var devices = payload.Property("ActivatedMachines", StringComparison.OrdinalIgnoreCase);
                payload[devices?.Name ?? "ActivatedMachines"] = JArray.FromObject(machines);
                var signDate = payload.Property("SignDate", StringComparison.OrdinalIgnoreCase);
                payload[signDate?.Name ?? "SignDate"] = ToUnixTimestamp(DateTime.UtcNow);
                return SignLocalPayload(payload.ToString(Formatting.None));
            }

            var licenseKeyToReturn = new LicenseKeyPI { ActivatedMachines = machines };
            licenseKeyToReturn.AllowedMachines = result.LicenseKey.AllowedMachines;
            licenseKeyToReturn.Block = result.LicenseKey.Block;
            licenseKeyToReturn.Created = ToUnixTimestamp(result.LicenseKey.Created);
            licenseKeyToReturn.Expires = ToUnixTimestamp(result.LicenseKey.Expires);

            if (result.LicenseKey.Customer != null)
            {
                licenseKeyToReturn.Customer = new CustomerPI { CompanyName = result.LicenseKey.Customer.CompanyName, Created = ToUnixTimestamp(result.LicenseKey.Customer.Created), Email = result.LicenseKey.Customer.Email, Id = result.LicenseKey.Customer.Id, Name = result.LicenseKey.Customer.Name };
            }

            licenseKeyToReturn.DataObjects = result.LicenseKey.DataObjects;
            licenseKeyToReturn.F1 = result.LicenseKey.F1;
            licenseKeyToReturn.F2 = result.LicenseKey.F2;
            licenseKeyToReturn.F3 = result.LicenseKey.F3;
            licenseKeyToReturn.F4 = result.LicenseKey.F4;
            licenseKeyToReturn.F5 = result.LicenseKey.F5;
            licenseKeyToReturn.F6 = result.LicenseKey.F6;
            licenseKeyToReturn.F7 = result.LicenseKey.F7;
            licenseKeyToReturn.F8 = result.LicenseKey.F8;

            licenseKeyToReturn.GlobalId = result.LicenseKey.GlobalId;
            licenseKeyToReturn.MaxNoOfMachines = result.LicenseKey.MaxNoOfMachines;
            licenseKeyToReturn.ID = result.LicenseKey.ID;
            licenseKeyToReturn.Key = result.LicenseKey.Key;

            licenseKeyToReturn.Notes = result.LicenseKey.Notes;
            licenseKeyToReturn.Period = result.LicenseKey.Period;
            licenseKeyToReturn.TrialActivation = result.LicenseKey.TrialActivation;
            licenseKeyToReturn.ProductId = result.LicenseKey.ProductId;
            licenseKeyToReturn.SignDate = ToUnixTimestamp(DateTime.UtcNow);

            return SignLocalPayload(JsonConvert.SerializeObject(licenseKeyToReturn));

            string SignLocalPayload(string payload)
            {
                return mlDsaSigner == null ? SignPayload(payload, signingKey) : mlDsaSigner(payload);
            }
        }

        private static string SignPayload(string data, string signingKey)
        {
            byte[] dataSign = Encoding.UTF8.GetBytes(data);
            string signature;
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048))
            {
                rsa.FromXmlString(signingKey);
                signature = Convert.ToBase64String(rsa.SignData(dataSign, "SHA256"));
            }

            return Newtonsoft.Json.JsonConvert.SerializeObject(new RawResponse
            {
                LicenseKey = Convert.ToBase64String(dataSign),
                Signature = signature,
                Message = "",
                Result = ResultType.Success
            });
        }

        public static string ProcessDeactivateRequest(byte[] stream, HttpWebRequest newRequest, HttpListenerContext context, APIMethod method, FloatingLeaseStore floatingLeases)
        {
            return ProcessDeactivateRequest(stream, newRequest, context, method, floatingLeases, null);
        }

        internal static string ProcessDeactivateRequest(byte[] stream, HttpWebRequest newRequest, HttpListenerContext context, APIMethod method, FloatingLeaseStore floatingLeases, ActivityEvent activity)
        {
            string bodyParams = System.Text.Encoding.Default.GetString(stream);
            var nvc = HttpUtility.ParseQueryString(bodyParams);

            int productId = -1;
            int.TryParse(nvc.Get("ProductId"), out productId);

            var licenseKey = nvc.Get("Key");
  
            bool floatingOption = false;
            bool.TryParse(nvc.Get("Floating"), out floatingOption);

            var machineCode = nvc.Get("MachineCode");
            activity = activity ?? ActivityEvent.Request(method, nvc);

            if (Program.NamedAssignments != null && (!floatingOption || !Program.localFloatingServer))
            {
                const string message = "Only the site administrator can release a named-user or device assignment.";
                ReturnResponse(ErrorResponse(message), context, activity);
                return message;
            }

            if (floatingOption)
            {
                var released = floatingLeases.Release(productId, licenseKey, machineCode, activity);
                ReturnResponse(JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Success }), context);
                return released
                    ? $"The license '{licenseKey}' and machine code '{machineCode}' were deactivated successfully."
                    : $"The license '{licenseKey}' and machine code '{machineCode}' were deactivated earlier or never activated.";
            }
            else
            {
                if (Program.LocalOnly)
                {
                    const string message = "Only local floating leases can be deactivated by this offline API.";
                    ReturnResponse(ErrorResponse(message), context, activity);
                    return message;
                }

                ForwardRequest(stream, newRequest, context, activity);
            }

            return null;

        }

        public static bool LoadLicenseFromPath(Dictionary<LAKey, LAResult> licenseCache, ConcurrentDictionary<LAKey, string> keysToUpdate, string path, Action<string> updates, IDictionary<string, string> fileErrors = null)
            => LoadLicenseFromPath(licenseCache, keysToUpdate, path, updates, fileErrors, null);

        internal static bool LoadLicenseFromPath(Dictionary<LAKey, LAResult> licenseCache, ConcurrentDictionary<LAKey, string> keysToUpdate,
            string path, Action<string> updates, IDictionary<string, string> fileErrors, ISet<string> configuredSources)
        {
            try
            {
                if (configuredSources != null)
                {
                    var fullPath = Path.GetFullPath(path);
                    configuredSources.Add(fullPath.Length > Path.GetPathRoot(fullPath).Length
                        ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : fullPath);
                }
                var files = File.GetAttributes(path).HasFlag(FileAttributes.Directory)
                    ? Directory.GetFiles(path, "*.skm") : new[] { path };
                bool allLoaded = true;
                foreach (var file in files)
                {
                    if (LoadLicenseFromFile(licenseCache, keysToUpdate, file, out var error))
                    {
                        fileErrors?.Remove(file);
                        updates($"File '{file}' OK.");
                    }
                    else
                    {
                        allLoaded = false;
                        if (fileErrors != null) fileErrors[file] = error;
                        updates($"File '{file}' was not loaded. {error}");
                    }
                }
                return allLoaded;
            }
            catch (Exception)
            {
                if (fileErrors != null) fileErrors[path] = "The configured path could not be read.";
                return false;
            }
        }

        public static bool LoadLicenseFromFile(Dictionary<LAKey, LAResult> licenseCache, ConcurrentDictionary<LAKey, string> keysToUpdate, string pathToFile, out string errorMessage)
        {
            return LoadLicenseFromFile(licenseCache, keysToUpdate, pathToFile, Program.RSAPublicKey, Program.cacheLength,
                out errorMessage, Program.OfflineTrust);
        }

        internal static bool LoadLicenseFromFile(Dictionary<LAKey, LAResult> licenseCache, ConcurrentDictionary<LAKey, string> keysToUpdate,
            string pathToFile, string publisherKey, int cacheDays, out string errorMessage, OfflinePackage offlineTrust = null)
        {
            try
            {
                if (offlineTrust != null && new FileInfo(pathToFile).Length > LocalLicenseFiles.MaxFileBytes)
                {
                    errorMessage = "Choose a signed .skm file of up to 8 MiB.";
                    return false;
                }

                if (!TryReadLicenseFile(File.ReadAllText(pathToFile), Path.GetFileName(pathToFile), publisherKey,
                    cacheDays, out var key, out var entry, out errorMessage, offlineTrust)) return false;

                entry.ActivationFilePath = Path.GetFullPath(pathToFile);
                if (!licenseCache.TryGetValue(key, out var previous) || previous.SignDate < entry.SignDate)
                    licenseCache[key] = entry;
                return true;
            }
            catch (Exception)
            {
                errorMessage = "The file could not be read as an activation file.";
                return false;
            }
        }

        internal static bool TryReadLicenseFile(string file, string fileName, string publisherKey, int cacheDays,
            out LAKey key, out LAResult result, out string errorMessage, OfflinePackage offlineTrust = null)
        {
            errorMessage = null;
            key = default(LAKey);
            result = null;

            try
            {
                if (offlineTrust != null)
                {
                    var payload = offlineTrust.ReadEntitlement(file);
                    var entry = ReadOfflineLicenseClaims(payload, cacheDays);
                    entry.ActivationFileName = fileName;
                    entry.Response = file;
                    key = new LAKey { Key = entry.LicenseKey.Key, ProductId = entry.LicenseKey.ProductId, SignMethod = 1 };
                    result = entry;
                    return true;
                }

                var response = Newtonsoft.Json.JsonConvert.DeserializeObject<RawResponse>(file);
                string publisherPayload;

                if (!string.IsNullOrEmpty(response.LicenseKey))
                {
                    // SignMethod = 1

                    var licenseBytes = Convert.FromBase64String(response.LicenseKey);
                    // Verify the exact bytes before projecting them. The legacy SDK's second
                    // projection throws when a signed license has ActivatedMachines: null.
                    if (!string.IsNullOrEmpty(publisherKey))
                    {
                        using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048))
                        {
                            rsa.FromXmlString(publisherKey);
                            if (response.Result != ResultType.Success || string.IsNullOrEmpty(response.Signature) ||
                                !rsa.VerifyData(licenseBytes, Convert.FromBase64String(response.Signature),
                                    System.Security.Cryptography.HashAlgorithmName.SHA256,
                                    System.Security.Cryptography.RSASignaturePadding.Pkcs1))
                            {
                                errorMessage = "The signature check failed or the signed file is too old.";
                                return false;
                            }
                        }
                    }

                    publisherPayload = Encoding.UTF8.GetString(licenseBytes);
                    var projection = JsonConvert.DeserializeObject<LicenseKeyPI>(publisherPayload);
                    // Restricted hosted responses may contain [null]. Only normalize the
                    // display projection. Imported files still require valid device entries.
                    if (fileName == null)
                        projection.ActivatedMachines?.RemoveAll(device => device == null);

                    var licenseKey = projection.ToLicenseKey();
                    licenseKey.RawResponse = response;

                    key = new LAKey { Key = licenseKey.Key, ProductId = licenseKey.ProductId, SignMethod = 1 };
                    
                    result = new LAResult
                    {
                        LicenseKey = licenseKey,
                        SignDate = licenseKey.SignDate,
                        Response = file
                    };

                }
                else
                {
                    // SignMethod = 0
                    publisherPayload = file;
                    var licenseKey = Newtonsoft.Json.JsonConvert.DeserializeObject<LicenseKey>(file);

                    key = new LAKey { Key = licenseKey.Key, ProductId = licenseKey.ProductId, SignMethod = 0 };
                    result = new LAResult
                    {
                        LicenseKey = licenseKey,
                        SignDate = licenseKey.SignDate,
                        Response =
                        JsonConvert.SerializeObject(new KeyInfoResult { Result = ResultType.Success, LicenseKey = licenseKey })
                    };

                }

                if (string.IsNullOrWhiteSpace(key.Key))
                {
                    errorMessage = "The file does not contain a license key.";
                    return false;
                }

                if (!string.IsNullOrEmpty(publisherKey) &&
                    ((DateTime.UtcNow - result.SignDate).TotalDays >= cacheDays ||
                    (key.SignMethod == 0 && !result.LicenseKey.HasValidSignature(publisherKey, cacheDays).IsValid())))
                {
                    errorMessage = "The signature check failed or the signed file is too old.";
                    return false; 
                }

                result.ActivationFileName = fileName;
                var fields = OfflinePackage.Parse(publisherPayload);
                var machineLimit = fields.GetValue("MaxNoOfMachines", StringComparison.OrdinalIgnoreCase);
                var devices = fields.GetValue("ActivatedMachines", StringComparison.OrdinalIgnoreCase);
                result.PublisherVerified = !string.IsNullOrEmpty(publisherKey) && (key.SignMethod == 1 || result.LicenseKey.RawResponse == null);
                result.SignedMachineLimit = result.PublisherVerified && result.LicenseKey.MaxNoOfMachines >= 0
                    && machineLimit?.Type == Newtonsoft.Json.Linq.JTokenType.Integer
                    ? (int?)result.LicenseKey.MaxNoOfMachines : null;
                result.HasSignedDeviceList = result.PublisherVerified && devices is JArray list && list.All(device => device is JObject);
                result.HasSignedAssignmentFields = result.SignedMachineLimit.HasValue
                    && (result.HasSignedDeviceList || devices?.Type == JTokenType.Null);
                if (result.PublisherVerified)
                    result.ResetRules = CounterResets.ReadRules(result.LicenseKey.DataObjects);

            }
            catch (InvalidDataException ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            catch (Exception)
            {
                errorMessage = "The file could not be read as an activation file.";
                return false;
            }

            return true;
        }

        internal static LAResult ReadOfflineLicenseClaims(string payload, int? cacheDays, TimeSpan allowedFutureSkew = default, DateTimeOffset? now = null)
        {
            var fields = OfflinePackage.Parse(payload);
            var devices = fields["ActivatedMachines"];
            if (fields["ProductId"]?.Type != JTokenType.Integer || fields["Key"]?.Type != JTokenType.String ||
                fields["Expires"]?.Type != JTokenType.Integer || fields["Block"]?.Type != JTokenType.Boolean ||
                fields["SignDate"]?.Type != JTokenType.Integer || fields["MaxNoOfMachines"]?.Type != JTokenType.Integer ||
                (devices?.Type != JTokenType.Array && devices?.Type != JTokenType.Null))
            {
                throw new InvalidDataException("The signed entitlement must include its identity, dates, block status, machine limit and device list.");
            }

            var license = fields.ToObject<LicenseKeyPI>().ToLicenseKey();
            if (license.ProductId <= 0 || string.IsNullOrWhiteSpace(license.Key) || license.MaxNoOfMachines < 0)
                throw new InvalidDataException("The signed entitlement identity or machine limit is invalid.");

            var age = (now?.UtcDateTime ?? DateTime.UtcNow) - license.SignDate;
            if (age < -allowedFutureSkew || (cacheDays.HasValue && age.TotalDays >= cacheDays.Value))
                throw new InvalidDataException("The license file needs a current ML-DSA publisher signature.");

            return new LAResult
            {
                LicenseKey = license,
                SignDate = license.SignDate,
                OfflinePublisherPayload = payload,
                PublisherVerified = true,
                SignedMachineLimit = license.MaxNoOfMachines,
                HasSignedDeviceList = devices.Type == JTokenType.Array,
                HasSignedAssignmentFields = true,
                ResetRules = CounterResets.ReadRules(license.DataObjects)
            };
        }

        internal static bool SameOrigin(Uri origin, Uri target) =>
            target.IsAbsoluteUri && target.UserInfo.Length == 0 && origin.Scheme == target.Scheme &&
            origin.IdnHost == target.IdnHost && origin.Port == target.Port;

        internal static HttpWebRequest CreateUpstreamRequest(Uri origin, Uri target)
        {
            if (!SameOrigin(origin, target)) throw new InvalidOperationException("The destination must use the configured upstream origin.");
            var request = WebRequest.CreateHttp(target);
            request.AllowAutoRedirect = false;
            return request;
        }

        public static string ForwardRequest(byte[] originalStream, HttpWebRequest newRequest, HttpListenerContext context)
            => ForwardRequest(originalStream, newRequest, context, null);

        internal static string ForwardRequest(byte[] originalStream, HttpWebRequest newRequest, HttpListenerContext context, ActivityEvent activity)
        {
            if (Program.LocalOnly)
            {
                var error = ErrorResponse("Upstream requests are unavailable in the signed offline configuration.");
                ReturnResponse(error, context, activity);
                return error;
            }

            if (activity != null) activity.Source = "forwarded";

            var output = FetchUpstream(originalStream, newRequest, context);
            return WriteForwardedResponse(output, context, activity);
        }

        private static byte[] FetchUpstream(byte[] originalStream, HttpWebRequest newRequest, HttpListenerContext context)
        {
            if (Program.LocalOnly)
                throw new InvalidOperationException("The signed configuration requires offline operation.");

            var origin = newRequest.RequestUri;
            for (int redirects = 0; ; redirects++)
            {
                newRequest.AllowAutoRedirect = false;
                if (newRequest.Method != "GET" && newRequest.Method != "HEAD")
                {
                    using (var requestStream = newRequest.GetRequestStream())
                        requestStream.Write(originalStream, 0, originalStream.Length);
                }
                using (var upstream = (HttpWebResponse)newRequest.GetResponse())
                {
                    int status = (int)upstream.StatusCode;
                    if (status != 301 && status != 302 && status != 303 && status != 307 && status != 308)
                    {
                        using (var body = upstream.GetResponseStream()) return ReadToByteArray(body);
                    }

                    var location = upstream.Headers[HttpResponseHeader.Location];
                    if (redirects >= 10 || string.IsNullOrWhiteSpace(location) ||
                        !Uri.TryCreate(newRequest.RequestUri, location, out var next) || !SameOrigin(origin, next))
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.BadGateway;
                        return Encoding.UTF8.GetBytes(ErrorResponse("The upstream returned an unsupported redirect."));
                    }

                    var redirected = CreateUpstreamRequest(origin, next);
                    redirected.Method = (status == 303 && newRequest.Method != "HEAD") ||
                        ((status == 301 || status == 302) && newRequest.Method == "POST") ? "GET" : newRequest.Method;
                    if (redirected.Method != "GET") redirected.ContentType = newRequest.ContentType;
                    redirected.UserAgent = newRequest.UserAgent;
                    newRequest = redirected;
                }
            }
        }

        // A redirect rejected by the relay is a gateway error, not a publisher denial.
        private static short ResponseState(HttpListenerContext context, string response) =>
            context.Response.StatusCode == (int)HttpStatusCode.BadGateway
                ? KeyLogStates.Error : ActivityLog.ResponseState(response);

        private static string WriteForwardedResponse(byte[] output, HttpListenerContext context, ActivityEvent activity)
        {
            var response = Encoding.UTF8.GetString(output);
            if (activity != null)
            {
                var state = ResponseState(context, response);
                if (activity.Operation == nameof(APIMethod.Deactivate) && state == KeyLogStates.Success)
                {
                    Program.OnlineTrust?.InvalidateDeactivatedDevice(activity.License, activity.Device,
                        activity.SuccessState == KeyLogStates.FloatingReleased);
                    Program.RsaProxy?.InvalidateDeactivatedDevice(activity.License, activity.Device,
                        activity.SuccessState == KeyLogStates.FloatingReleased);
                }

                if (activity.Operation == "Activate" && state == KeyLogStates.Success && !string.IsNullOrEmpty(Program.RSAPublicKey)
                    && TryReadVerifiedResponse(response, out var identity, out var verified)
                    && identity.ProductId == activity.License.ProductId && identity.Key == activity.License.Key)
                    activity.ObserveForwardedActivation(verified);
                Program.Activity?.TryRecord(activity, state);
            }
            context.Response.OutputStream.Write(output, 0, output.Length);
            context.Response.KeepAlive = false;
            context.Response.ContentType = "application/json";
            context.Response.Close();

            return response;
        }

        private static bool TryReadVerifiedResponse(string response, out LAKey key, out LAResult file)
            => TryReadVerifiedResponse(response, Program.RSAPublicKey, Program.cacheLength, out key, out file);

        internal static bool TryReadVerifiedResponse(string response, string publisherKey, int cacheDays,
            out LAKey key, out LAResult file)
        {
            key = default(LAKey);
            file = null;
            try
            {
                var payload = OfflinePackage.Parse(response).GetValue("LicenseKey", StringComparison.OrdinalIgnoreCase);
                var signed = payload?.Type == Newtonsoft.Json.Linq.JTokenType.Object ? payload.ToString(Formatting.None) : response;
                return TryReadLicenseFile(signed, null, publisherKey, cacheDays, out key, out file, out _)
                    && file.PublisherVerified;
            }
            catch (JsonException) { return false; }
        }

        internal static void ReturnResponse(string response, HttpListenerContext context, ActivityEvent activity)
        {
            if (activity != null && !activity.Recorded)
                Program.Activity?.TryRecord(activity, ResponseState(context, response));

            ReturnResponse(response, context);
        }

        public static void ReturnResponse(string response, HttpListenerContext context)
        {
            var output = System.Text.Encoding.UTF8.GetBytes(response);
            context.Response.ContentType = "application/json";
            context.Response.KeepAlive = false;
            context.Response.OutputStream.Write(output, 0, output.Length);
            context.Response.Close();
        }

        public static void HTMLResponse(string title, string body, HttpListenerContext context)
        {
            ServerPages.WriteHtmlPage(context.Response, title, body);
            context.Response.Close();
        }

        public static APIMethod GetAPIMethod(string path)
        {
            var parts = path.Split('?')[0].Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            APIMethod method;
            if (parts.Length != 3 || !string.Equals(parts[0], "api", StringComparison.OrdinalIgnoreCase)
                || !Enum.TryParse(parts[2], true, out method) || !Enum.IsDefined(typeof(APIMethod), method)
                || !string.Equals(method.ToString(), parts[2], StringComparison.OrdinalIgnoreCase))
                return APIMethod.Unknown;

            var area = "data";
            if (method == APIMethod.RegisterEvent || method == APIMethod.RegisterEvents) area = "ai";
            else if (method == APIMethod.Activate || method == APIMethod.Deactivate || method == APIMethod.GetKey) area = "key";
            return string.Equals(parts[1], area, StringComparison.OrdinalIgnoreCase) ? method : APIMethod.Unknown;
        }

        public static byte[] ReadToByteArray(Stream inputStream, int v = 1024)
        {
            // from: https://stackoverflow.com/a/221941/1275924
            byte[] buffer = new byte[16 * v];
            using (MemoryStream ms = new MemoryStream())
            {
                int read;
                while ((read = inputStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        public static void UpdateLocalCache(ConcurrentDictionary<LAKey, string> keysToUpdate, string pathToCacheFolder = null)
        {
            var keysToSave = keysToUpdate.Keys.ToList();

            string path = "";

            if (!string.IsNullOrWhiteSpace(pathToCacheFolder))
            {
                path = Path.Combine(pathToCacheFolder, "cache");
            }
            else
            {
                path = Path.Combine(Directory.GetCurrentDirectory(), "cache");
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
            
            foreach (var key in keysToSave)
            {
                string res = null;
                if (keysToUpdate.TryRemove(key, out res))
                {
                    System.IO.File.WriteAllText(Path.Combine(path, $"{key.ProductId}.{key.Key}.{key.SignMethod}.skm"), res);
                }
            }
        }

        public static string LoadFromLocalCache(Dictionary<LAKey, LAResult> licenseCache, Action<string> updates, string pathToCacheFolder = null)
        {
            return LoadFromLocalCache(licenseCache, updates, pathToCacheFolder, Program.LocalFiles);
        }

        internal static string LoadFromLocalCache(Dictionary<LAKey, LAResult> licenseCache, Action<string> updates,
            string pathToCacheFolder, LocalLicenseFiles localFiles)
        {
            string path = "";

            if (!string.IsNullOrWhiteSpace(pathToCacheFolder))
            {
                path = Path.Combine(pathToCacheFolder, "cache");
            }
            else
            {
                path = Path.Combine(Directory.GetCurrentDirectory(), "cache");
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            if (!Directory.Exists(path)) { return "Could not load the cache."; }

            var files = Directory.GetFiles(path);

            int filecount = 0;
            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                int first = name.IndexOf('.');
                int last = name.LastIndexOf('.');
                if (!string.Equals(Path.GetExtension(file), ".skm", StringComparison.OrdinalIgnoreCase)
                    || first < 1 || last <= first + 1 || !int.TryParse(name.Substring(0, first), out var product)
                    || !int.TryParse(name.Substring(last + 1), out var format) || (format != 0 && format != 1)) continue;

                var key = new LAKey
                {
                    ProductId = product,
                    Key = name.Substring(first + 1, last - first - 1),
                    SignMethod = format
                };

                var result = new LAResult();
                if (localFiles?.Manages(LocalLicenseFiles.Identity(key)) == true) continue;
                var fileContent = File.ReadAllText(file);
                result.Response = fileContent;

                if (!string.IsNullOrEmpty(Program.RSAPublicKey))
                {
                    // A legacy cache entry wraps its signed key in the API response envelope.
                    if (!TryReadVerifiedResponse(fileContent, out var signedKey, out result) || !signedKey.Equals(key))
                    {
                        updates($"The file '{file}' was not loaded from the cache. The signed license could not be verified.");
                        continue;
                    }
                    result.Response = fileContent;
                }
                else if (key.SignMethod == 0)
                {
                    result.LicenseKey = Newtonsoft.Json.JsonConvert.DeserializeObject<KeyInfoResult>(fileContent).LicenseKey;
                    result.SignDate = result.LicenseKey.SignDate;
                }
                else
                {
                    var response = Newtonsoft.Json.JsonConvert.DeserializeObject<RawResponse>(fileContent);
                    result.LicenseKey = JsonConvert.DeserializeObject<LicenseKeyPI>(System.Text.UTF8Encoding.UTF8.GetString(Convert.FromBase64String(response.LicenseKey))).ToLicenseKey();
                    result.SignDate = result.LicenseKey.SignDate;
                }


                if (licenseCache.ContainsKey(key))
                {
                    if(licenseCache[key].SignDate < result.SignDate)
                    {
                        filecount++;
                        licenseCache[key] = result;
                        updates($"The cache was updated with '{file}'. The license was previously loaded from file was overridden.");
                    }
                    else
                    {
                        updates($"The file '{file}' was not loaded from the cache, since a newer version was provided manually.");
                    }
                }
                else
                {
                    licenseCache.Add(key, result);
                    filecount++;
                    updates($"The file '{file}' was loaded from the cache.");
                }
                
            }

            return $"Loaded {filecount}/{files.Count()} file(s) from cache.";
        }

        public static long ToUnixTimestamp(DateTime time)
        {
            var epoch = time - new DateTime(1970, 1, 1, 0, 0, 0);

            return (long)epoch.TotalSeconds;
        }

        public static LicenseServerConfiguration ReadConfiguration(string config, string existingRSAPublicKey = null)
        {
            try
            {
                var serializedData = MessagePackSerializer.Deserialize<SerializedLSC>(Convert.FromBase64String(config));

                var extractedConfig = MessagePackSerializer.Deserialize<LicenseServerConfiguration>(serializedData.LSC);

                using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048))
                {
                    if (existingRSAPublicKey != null)
                    {
                        rsa.FromXmlString(existingRSAPublicKey);
                    }
                    else
                    {
                        rsa.FromXmlString(extractedConfig.RSAPublicKey);
                    }

                    if (!rsa.VerifyData(serializedData.LSC, serializedData.Signature, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1))
                        return null;

                    if (extractedConfig.LogRetentionDays < 0) return null;
                    if (extractedConfig.LogRetentionDays == 0) extractedConfig.LogRetentionDays = null;

                    return extractedConfig;
                }
            }
            catch(Exception ex) { return null; }

            return null;
        }

        public static LicenseServerConfiguration ReadFromEnvironmentVariables(LicenseServerConfiguration config)
        {
            var lsc = new LicenseServerConfiguration();
            if(config != null)
            {
                lsc = config;
            }

            var offlineMode = false;
            if (!lsc.EnforceOffline && bool.TryParse(Environment.GetEnvironmentVariable("cryptolens_offlinemode"), out offlineMode))
            {
                lsc.OfflineMode = offlineMode;
            }

            var port = 0;
            if (int.TryParse(Environment.GetEnvironmentVariable("cryptolens_port"), out port))
            {
                lsc.Port = port;
            }

            var activationFileFolder = Environment.GetEnvironmentVariable("cryptolens_activationfilefolder");
            if (!string.IsNullOrEmpty(activationFileFolder))
            {
                lsc.ActivationFiles = new List<string> { activationFileFolder };
            }

            var configFilePath = Environment.GetEnvironmentVariable("cryptolens_pathtoconfigfile");
            if (!string.IsNullOrEmpty(configFilePath))
            {
                lsc.PathToConfigFile = Environment.GetEnvironmentVariable("cryptolens_pathtoconfigfile");
            }

            var cacheFolderPath = Environment.GetEnvironmentVariable("cryptolens_cachefolder");
            if (!string.IsNullOrEmpty(cacheFolderPath))
            {
                lsc.PathToCacheFolder = Environment.GetEnvironmentVariable("cryptolens_cachefolder");
            }

            var cacheLength = 0;
            if (int.TryParse(Environment.GetEnvironmentVariable("cryptolens_cachelength"), out cacheLength))
            {
                // Folder imports and uploads must honor the same signed file age.
                // Legacy configurations retain the original environment override.
                lsc.CacheLength = lsc.EnforceOffline ? Math.Min(lsc.CacheLength, cacheLength) : cacheLength;
            }

            if (config == null)
            {
                lsc.ValidUntil = DateTime.MaxValue;
            }

            return lsc;
        }

        public static Dictionary<string,string> ProcessCommandLineArgs(string[] args, Action<string> updates)
        {
            var result = new Dictionary<string, string>();

            for (int i = 0; i < args.Length; i += 2)
            {
                if (args[i].StartsWith("-") && i + 1 < args.Length)
                {
                    string key = args[i].Substring(1);
                    string value = args[i + 1];
                    result[key] = value;
                }
                else
                {
                    updates($"Warning: Ignored invalid or incomplete argument pair starting at index {i}");
                }
            }

            return result;
        }
    }

    public enum APIMethod
    {
        Unknown = 0,
        Activate = 1,
        IncrementIntValueToKey = 2,
        DecrementIntValueToKey = 3,
        GetKey = 4,
        Deactivate = 5,
        AddDataObjectToKey, ListDataObjectsToKey, AddDataObjectToMachineCode, ListDataObjectsToMachineCode,
        IncrementIntValueToMachineCode, DecrementIntValueToMachineCode,
        RegisterEvent, RegisterEvents
    }
}
