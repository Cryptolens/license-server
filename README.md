# License Server

> **Note**: a seprate subscription is required to use the license server: https://cryptolens.io/products/license-server/

## Idea
**Problem**: Large companies tend to have strict policies that restrict certain machines to have direct internet access. This is a problem if we want license files on them to be up-to-date.

**Solution**: We allow one computer, the *license server*, to have internet access. All the machines in the network will contact the license server and it will in turn contact Cryptolens. Alternatively, the *license server* can store a copy of the license files and work offline.

![](example.png)

## Docker

Set `cryptolens_configurationstring` to the signed Configuration Data and run `docker compose up -d` from `container/`. [Docker setup for Windows, macOS and Linux](container/README.md)

The local test archive is at `artifacts/test-only/license-server-2.13-container.3-linux-amd64/license-server-2.13-container.3-linux-amd64.tar.gz`. Release maintainers can generate a signed offline bundle with the [packaging script](container/package.sh).

## Getting started
Since v2.12-rc, there are two ways you can configure the server. Either, you can use the [pre-built version](https://github.com/Cryptolens/license-server/releases) of the server or you can use the configuration string from [this page](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False) and build the server yourself.

### Using the pre-built license server
You can use our [pre-built binaries](https://github.com/Cryptolens/license-server/releases) for all use cases (including the **local floating license server** feature).

When you use the binaries, you can either store the configuration in the config file (as we describe later), configure the server using environment variables (read more [here](#alternative-ways-to-configure-the-server)) or pass on the configuration as a command line variable (read more [here](#providing-the-configuration-string-as-command-line-argument)).

Please keep in mind that the license server will **only read the environment variables** or the **-config command line parameter** if you run it as a service (read more [here](#providing-the-configuration-string-as-command-line-argument)), unless you set `cryptolens_configurationstring` environment variable with the configuration string from [this page](https://app.cryptolens.io/extensions/LicenseServer).

To sum up, you can start the server in two ways:
1. If you choose to use environment variable, you would need to set `cryptolens_configurationstring` to the configuration string.
2. If you instead want to supply the configuration string as a command line argument, you can start the server using as follows:
```
LicenseSerer.exe -config <the configuration string>
```
3. By using a `config.json` file (not recommended).

### Building the server yourself
If you need the local floating license server and cannot use environment variables or pass the configuration string as a command line argument as described [here](#alternative-ways-to-configure-the-server), the license server needs to be compiled on your end to create the binaries. All configuration is stored inside the `ConfigurationFromCryptolens` variable in `Program.cs`, which can be created on [this page](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False). In other words, there is no need to provide any arguments when calling the license server or use an external configuration file.

The license server can be compiled on most operating systems and the process is as follows:

#### Install .NET

> To build all targets in the current checkout, use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The .NET 6 instructions below apply to older releases.

To install .NET, visit https://dotnet.microsoft.com/en-us/download/dotnet/6.0 and download the SDK (i.e. not the runtime).

#### Configuring the server
There are three steps involved:

1. Visit [the configuration page](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False) to create a configuration that will make the server work in standard mode.
2. Copy the configuration string and paste it in the `ConfigurationFromCryptolens` variable in `Program.cs`.
3. Environment variables can also be used to change configuration data for a specific user. Please read more [here](#alternative-ways-to-configure-the-server).

Later in this tutorial, there are examples of calling the license server using command line arguments. We recommend to use the configuration string as described in (1) if possible. If you have any questions, please reach out to us at support@cryptolens.io.

#### Building the server
To build the server, you can run the following command in the folder that contains the `LicenseServerCore.sln` file:

```
dotnet build LicenseServerCore.sln --configuration Release
```

From now on, you can use the instructions further down on this page to launch the executable.

## Starting the server

In order to launch the server, you need to run `LicenseServer.exe` as an administrator (you can download it [here](https://github.com/Cryptolens/license-server/releases)). The default port is 8080 but this can be changed.
One way of doing it is to run CMD as an administrator and then type the command below:

```
C:\> LicenseServer.exe 5000
```

For newer versions of the license server, you can [this configuration](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False&Port=5000) to set the port to 5000.

> Please make sure to check that this port is open so that other computers in the network can access it (shown below).

### Running as a Windows service
If you would like to run the license server as a service on Windows, you can accomplish that as described [here](#running-the-license-server-as-a-service).

### Running on Linux and Mac
To run the license server on either Linux or Mac, you need to make sure that .NET 5 runtime or later is installed (read more [here](https://dotnet.microsoft.com/download/dotnet/5.0)). Once it is installed, the license server can be started as follows:

```
dotnet LicenseServer.dll
```

In the rest of the article, you just need to add `dotnet` before launching the server. Everything else is the same. Based on our tests, no sudo access is needed to run the license server on Linux.

## Allowing ports (Windows only)

In order to allow other computers in the network to access the license server, you need to open up the desired port in the firewall. 
If you use the default firewall, it can be opened as follows:

1. Run `wf.msc`
2. Right click on **Inbound Rules** and then click on **Add Rule**
3. Ryle type should be **Port**
4. **Specific local ports** should be checked, and the textbox at the right of it should be set to 5000 (or any other port of your choosing).
5. Click next through the entire wizzard and that should be it.

## Connect to the server

Depending on which of our client SDKs you use, there will be a different way to provide the URL of the license server. For example, if you use the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet), every API method (such as Key.Activate) will have an extra parameter `LicenseServerUrl`, which can be used to provide the URL of the license server.

## Additional features

There are two versions of the license server, `v1.*` and `v2.*`. If you only need the request forwarding feature, `v.1.*` version will suffice. If you want to use the extra features listed below, you can use `v2.*` version instead.

### Enable caching of licenses
Since v2.0 there is a way to cache responses to `Key.Activate`, which helps to reduce the number of requests sent to Cryptolens. This is useful especially if your clients would have temporary internet connectivity issues. To enable license caching, you need to specify how long the license server should store each license. Note: if your application uses the `signatureExpirationInterval` parameter in `HasValidSignature`, the lifetime of the cache on the license server needs to be either equal to `signatureExpirationInterval` or less. Otherwise, your client application will throw an error.

As an example, to launch the server that caches licenses for 10 days, it can be started as follows:

```
C:\> LicenseServer.exe 8080 10
```

For newer versions of the license server, you can use [this configuration](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False&CacheLength=10&Port=8080) instead.

#### Customers who are permanently offline
The default behaviour of the server is to *always* attempt to get the latest copy of the license. However, if you know that the license server will not have access to the internet, it is better to enable the *offline mode* so that the license server always reads from cache.

To enable offline mode, you can launch the server as follows (or use [this configuration string](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=True&LocalFloatingServer=False&CacheLength=10&Port=8080)):

```
C:\> LicenseServer.exe 8080 10 work-offline
```

In this case, it is a good idea to provide the license files (aka. activation files) that you want to load into the server. You only need to do it once or when the cache needs to be updated. If the license file (with a `.skm` extension) is in the *Downloads* folder, it can be loaded as follows (or use [this configuration string](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=True&LocalFloatingServer=False&CacheLength=10&Port=8080&ActivationFileFolder=C:\Users\User%20Name\Downloads)):

```
C:\> LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads"
```

If you want to load a specific list of files and folders, they can be separated by a semi-colon ';'.
```
C:\> LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads";"C:\temp\file.skm"
```

##### Floating licenses offline
If you want to use [floating licensing](https://help.cryptolens.io/licensing-models/floating) in offline mode (for example, to restrict the maximum number of containers a user can start), it can be done as follows:

1. Visit [https://app.cryptolens.io/extensions/licenseserver](https://app.cryptolens.io/extensions/licenseserver) and copy the "License server configuration" and "RSA Public Key".
2. When verifying the signature inside your application, please use the RSA Public Key on this page instead of the one you would normally use when your application can access our API. This key will only work with the license server that uses the configuration above.
3. In the license server project, paste the value of "license server configuration" to `ConfigurationFromCryptolens` variable in `Program.cs`. In newer versions, you can choose to place the configuration string in an environment variable (`cryptolens_configurationstring`) or by supplying it as a command line argument (**-config**).
4. Compile the license server in release mode.
5. In the release folder, create a new folder called "licensefiles".
6. Visit the [product page](https://app.cryptolens.io/Product) and click on the yellow button next to the license key that belongs to your client (to manage all activations). Now, click on "Download activation file" and put this file into the "licensefiles" folder created earlier.
7. You can now send the license server (in the release folder, including all the files and folders) to your client.

> **Note (for .NET users)** For the time being, `Key.Activate` needs to be called the same way as the in the Unity example: https://help.cryptolens.io/getting-started/unity

```cs
// call to activate
var result = Key.Activate(token: auth, productId: 3349, key: "GEBNC-WZZJD-VJIHG-GCMVD", machineCode: "foo", floatingTimeInterval: 150, LicenseServerUrl: "http://192.168.0.2:8080");

// obtaining the license key (and verifying the signature automatically).
var license = LicenseKey.FromResponse("RSAPubKey", result);
```
> **Note** If the local license server is enabled, floating license status will not be synchronized with Cryptolens, even if online mode is enabled. Moreover, GetKey request will return the information stored on the local license server and sign it using the local license server's private key. This means that if you have enabled floating licensing offline, you need to use public key that was shown on the [configuration page](https://app.cryptolens.io/extensions/LicenseServer) for both `Activate` and `GetKey` requests.

If you need to deactivate machine earlier, you can use the Deactivate method with `Floating=true`, similar to the way it would have been done when calling Cryptolens' Web API:

```cs
var result = Key.Deactivate("", new DeactivateModel { ProductId = 3349, Key = "key", MachineCode = "machine", LicenseServerUrl = "http://192.168.0.2:8080", Floating = true });
```

The server stores limited floating seats in the `floating_leases` table of `license-service.sqlite` under the configured cache folder, or its working directory by default. Restarts preserve the existing expiry. The server needs write access to that folder. When upgrading from an in-memory version, allow its outstanding leases to expire before issuing new seats.

To obtain the list of all activated floating machines, you can use the GetKey call:

```cs
var result = Key.GetKey(token: "", productId: 3349, key: "", LicenseServerUrl: "http://192.168.0.2:8080");

// obtaining the license key (and verifying the signature automatically).
var license = LicenseKey.FromResponse("RSAPubKey", result);
```

##### Named Users and Node-Locked Devices Offline

Enable **Allow Local Node-Locked Activations** when generating the signed server configuration. Set a positive cache length. Leave the reassignment cooldown blank to make assignments permanent, enter `0` for immediate seat reuse, or enter the number of days a released seat must be held.

1. Put the publisher-signed license file in the activation folder. The first import copies its device assignments into `license-service.sqlite`. Replacing the file updates license terms and keeps local assignments. Keep the database when replacing the container.
2. To manage seats, set `LICENSE_SERVER_ADMIN_PASSWORD` in the server environment and restart the process. With Docker Compose, run `docker compose up -d` from the Compose directory to apply the new environment. Open **Licenses**, expand the license, and enter the user or device ID your application sends as `MachineCode`. Use HTTPS when entering the password over the network.
3. Point the application at the local server, use `SignMethod=1`, and verify the response with the local server public key shown on the configuration page. A regular activation checks an existing assignment. The administrator assigns or releases seats.

For example, a five-seat license with three assigned users starts with two available seats. Active floating leases also consume seats when both modes are enabled. A release stops new signed responses for that ID. Applications that cache responses can continue accepting an earlier signature until their configured freshness interval runs out. Choose a cooldown that covers that interval when overlap matters.

##### Usage-based licensing offline
If the license server is set to work offline, it is still possible to collect information about usage (that is stored in data objects) and bill your clients for it.
At the time of writing, only data objects associated with a license key can be used.

To get started, please follow the same steps as described in the [floating license offline](#floating-licenses-offline) section. When creating the configuration file, please make sure that _offline mode_ is enabled.

When this is done, all usage information will be stored in the "usage" folder. The structure of the logs is described here: [https://eprint.iacr.org/2021/937](https://eprint.iacr.org/2021/937)

> **Note:** The license file in the `licensefiles` folder needs to have the data objects that will be incremented or decremented. Otherwise, the license server will throw an error.


### Loading settings from a config file

> **Note** In newer versions of the license server, we recommend to create a [configuration string](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False) as described in the beginning of this page.

To make it easier to deploy the license server on customer site, you can add all settings into `config.json` in the same folder as the server. The structure of the configuration file is shown below:

```
{
    "Port" : 8080,
    "CacheLength": 365,
    "OfflineMode" : True,
    "ActivationFiles" : ["C:\Users\User Name\Downloads"]
}
```

The `ActivationFiles` can either reference a specific file or a folder. If it references a folder, all files with the `.skm` extension will be loaded.


### Running the license server as a service
The license server can run as a Windows service in the background. This can be accomplished as follows (using [sc](https://docs.microsoft.com/en-us/windows-server/administration/windows-commands/sc-create)). Note, these commands need to be ran as an Administrator:

```
sc create license-server binpath="D:\path\to\licenseserver\LicenseServer.exe" start=auto
net start license-server
```

Note: the path to the license server needs to be absolute. It's important that you provide a configuration string that can be obtained at can be obtained on [https://app.cryptolens.io/extensions/licenseserver](https://app.cryptolens.io/extensions/licenseserver). When creating a new configuration, please set **Activation file folder** to an absolute path. For example, **C:\license-files**. 

Once you have the configuration string, you have three ways that you can start the server:

#### If you have compiled the server yourself
1. Copy the configuration string that you obtained above into `ConfigurationFromCryptolens` variable and build the License Server yourself.

#### If you are using the pre-built binaries
1. Create an environment variable `cryptolens_configurationstring` with the configuration string from above.
2. Supply the configuration string (from above) as a command line argument when registering LicenseServer.exe as a service, as follows:
```
sc create license-server binpath="D:\path\to\licenseserver\LicenseServer.exe -config <the configuration string>" start=auto
```

We have tested the license server version that targets .NET Framework 4.6.1.

Below are other useful commands:
```
sc stop license-server
sc queryex license-server
sc delete  license-server
```

> To obtain information about server status, e.g. the IP it is listening or if any errors have occurred, you can use the Windows Event log.

If you need any help, please let us know at support@cryptolens.io.

### Alternative ways to configure the server

#### Using environment variables

It is also possible to configure the license server using environment variables. For now, the license server will only read the environment variables in two cases:

1. If the `ConfigurationFromCryptolens` in Program.cs is not null or empty.
2. If license server runs as a service (Windows).

For example, if you prefer to use the environment variables, you can set `ConfigurationFromCryptolens` to any string value and then rely on the environment variables. Alternatively, you can create a configuration string at https://app.cryptolens.io/extensions/licenseserver and then set "path to config file" to `USE_ENVIRONMENT_VARIABLES`.

Cryptolens uses the following environment variables:

| Name   | Description      |
|----------|-------------|
| `cryptolens_offlinemode` | Specifies if the license server should contact the central server (if set to false) or rely on the cached version if such exists (if set to true). When set to true, the license server will at first try the cache before attempting to contact the license server. |
| `cryptolens_port` | The port to use. |
| `cryptolens_activationfilefolder` | The path to the folder with activation files. Please set it to an absolute path when running the license server as a service. |
| `cryptolens_cachelength` | The amount of days until a new license file should be obtained. |
| `cryptolens_pathtoconfigfile` | The path to the configuration file. This can be useful if you anticipate that your clients might need to change certain properties more often, and then it may be easier to change the file rather than restarting the machine (which is often required for the environment variables to take effect). For now, you can set the port and the folder to the activation files. If you plan to run the server as a service, please set this to absolute path.|
| `cryptolens_cachefolder` | Path to the cache folder. If you plan to run the server as a service, please set this to absolute path. |
| `cryptolens_configurationstring` | An optional parameter that you can use to provide the configuration string that would normally need to be added in the code. The license server will always check for this environment variable at start and it will have priority over command line arguments.|

> **Note**: when running the license server as a service, all paths to files and folders need to be **absolute**.

#### Providing the configuration string as command line argument

Since version v2.13, you can pass on the configuration string as a command line argument, meaning that you can start the server as follows:

```
dotnet LicenseServer.exe -config <paste configuration string here>
```

The configuration string can be obtained at [https://app.cryptolens.io/extensions/licenseserver](https://app.cryptolens.io/extensions/licenseserver).
