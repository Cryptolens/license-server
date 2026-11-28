using System.IO;

namespace LicenseServer
{
    internal static class ServerDatabase
    {
        internal static string PreparePath(string dataDirectory)
        {
            Directory.CreateDirectory(dataDirectory);
            return Path.Combine(dataDirectory, "license-service.sqlite");
        }
    }
}
