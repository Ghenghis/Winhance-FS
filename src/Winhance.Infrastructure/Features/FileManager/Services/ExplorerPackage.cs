using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Winhance.Infrastructure.Features.FileManager.Services
{
    /// <summary>
    /// The sparse package of the Setup install (plans D7 and D1, owner decision 2026-12-12): the Windows 11 right-click
    /// menu entries and package identity for Winhance.exe. The release workflow builds it unsigned with makeappx from
    /// <c>extras/explorer/AppxManifest.xml</c>; the setup runs <c>Winhance.exe --explorer-package prepare</c>, which
    /// makes a self-signed certificate on this PC, signs a copy of the package with it and trusts the certificate
    /// (LocalMachine\TrustedPeople), then registers the package for the user. <c>--explorer-package remove</c> (at
    /// uninstall) takes the certificate out of the store again. The private key is never saved: it lives in memory
    /// while the package is signed, so nothing else can be signed with this certificate later.
    /// </summary>
    public static class ExplorerPackage
    {
        /// <summary>The package name (Identity Name in the manifest, packageName in App.manifest).</summary>
        public const string Name = "Winhance-FS.Explorer";

        /// <summary>The publisher: the manifest's Identity Publisher and the subject of the certificate made here.</summary>
        public const string Publisher = "CN=Winhance-FS Explorer Package";

        /// <summary>The application Id (manifest and App.manifest).</summary>
        public const string ApplicationId = "Winhance";

        /// <summary>The folder under the install folder that holds the package.</summary>
        public const string Folder = "ExplorerPackage";

        /// <summary>The unsigned package the setup installs.</summary>
        public const string UnsignedFile = "Winhance-FS.Explorer.msix";

        /// <summary>The signed copy that is registered.</summary>
        public const string SignedFile = "Winhance-FS.Explorer.signed.msix";

        /// <summary>The command-line switch the setup runs Winhance.exe with.</summary>
        public const string Switch = "--explorer-package";

        /// <summary>Code signing (the extended key usage a package signature needs).</summary>
        internal const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";

        /// <summary>Makes the self-signed certificate (subject <see cref="Publisher"/>, code signing, 10 years) with its
        /// private key in memory only.</summary>
        public static X509Certificate2 CreateCertificate(DateTimeOffset now)
        {
            using var rsa = RSA.Create(3072);
            var request = new CertificateRequest(Publisher, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(CodeSigningOid) }, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        }

        /// <summary>
        /// Signs an app package in place with <paramref name="certificate"/> (which has its private key), SHA-256, no
        /// timestamp: Windows' own signing API (SignerSignEx2 with the app package SIP), what signtool uses. The
        /// package's Publisher must equal the certificate subject. Throws <see cref="Win32Exception"/> on failure.
        /// </summary>
        public static void Sign(string packagePath, X509Certificate2 certificate)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Signing an app package needs Windows.");
            }

            var allocations = new List<IntPtr>();
            IntPtr Alloc<T>(T value)
                where T : struct
            {
                var p = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
                Marshal.StructureToPtr(value, p, false);
                allocations.Add(p);
                return p;
            }

            var fileName = Marshal.StringToHGlobalUni(Path.GetFullPath(packagePath));
            allocations.Add(fileName);
            IntPtr sipData = IntPtr.Zero;
            IntPtr contextSlot = IntPtr.Zero;
            try
            {
                var index = Marshal.AllocHGlobal(sizeof(uint));
                allocations.Add(index);
                Marshal.WriteInt32(index, 0);

                var fileInfo = Alloc(new SignerFileInfo { CbSize = (uint)Marshal.SizeOf<SignerFileInfo>(), FileName = fileName });
                var subject = Alloc(new SignerSubjectInfo
                {
                    CbSize = (uint)Marshal.SizeOf<SignerSubjectInfo>(),
                    Index = index,
                    SubjectChoice = 1, // SIGNER_SUBJECT_FILE
                    FileInfo = fileInfo,
                });
                var storeInfo = Alloc(new SignerCertStoreInfo
                {
                    CbSize = (uint)Marshal.SizeOf<SignerCertStoreInfo>(),
                    SigningCert = certificate.Handle,
                    CertPolicy = 8, // SIGNER_CERT_POLICY_CHAIN_NO_ROOT
                });
                var cert = Alloc(new SignerCert
                {
                    CbSize = (uint)Marshal.SizeOf<SignerCert>(),
                    CertChoice = 2, // SIGNER_CERT_STORE
                    CertStoreInfo = storeInfo,
                });
                var signature = Alloc(new SignerSignatureInfo
                {
                    CbSize = (uint)Marshal.SizeOf<SignerSignatureInfo>(),
                    AlgIdHash = 0x0000800C, // CALG_SHA_256: the hash makeappx packs with
                    AttrChoice = 0, // SIGNER_NO_ATTR
                });

                contextSlot = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(contextSlot, IntPtr.Zero);

                // The app package SIP reads the same arguments again from APPX_SIP_CLIENT_DATA.pSignerParams.
                var parameters = new SignerSignEx2Params
                {
                    SubjectInfo = subject,
                    SigningCert = cert,
                    SignatureInfo = signature,
                    SignerContext = contextSlot,
                };
                var paramsPtr = Alloc(parameters);
                sipData = Alloc(new AppxSipClientData { SignerParams = paramsPtr });
                parameters.SipData = sipData;
                Marshal.StructureToPtr(parameters, paramsPtr, false);

                var hr = SignerSignEx2(0, subject, cert, signature, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sipData, contextSlot, IntPtr.Zero, IntPtr.Zero);
                if (hr != 0)
                {
                    throw new Win32Exception(hr, $"Signing {Path.GetFileName(packagePath)} failed (0x{hr:X8}): {new Win32Exception(hr).Message}");
                }
            }
            finally
            {
                if (sipData != IntPtr.Zero)
                {
                    var state = Marshal.PtrToStructure<AppxSipClientData>(sipData).AppxSipState;
                    if (state != IntPtr.Zero)
                    {
                        Marshal.Release(state);
                    }
                }

                if (contextSlot != IntPtr.Zero)
                {
                    var context = Marshal.ReadIntPtr(contextSlot);
                    if (context != IntPtr.Zero)
                    {
                        _ = SignerFreeSignerContext(context);
                    }

                    Marshal.FreeHGlobal(contextSlot);
                }

                foreach (var p in allocations)
                {
                    Marshal.FreeHGlobal(p);
                }
            }
        }

        /// <summary>
        /// The subject of the certificate that signed an app package (its AppxSignature.p7x), or null when it is not
        /// signed. Reads the signature only; it does not check that Windows trusts it.
        /// </summary>
        public static string? SignerSubject(string packagePath)
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(packagePath);
            var entry = zip.GetEntry("AppxSignature.p7x");
            if (entry == null)
            {
                return null;
            }

            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();

            // AppxSignature.p7x is "PKCX" followed by a PKCS #7 SignedData.
            if (bytes.Length < 4 || Encoding.ASCII.GetString(bytes, 0, 4) != "PKCX")
            {
                return null;
            }

            var cms = new System.Security.Cryptography.Pkcs.SignedCms();
            cms.Decode(bytes.AsSpan(4).ToArray());
            return cms.SignerInfos.Count == 0 ? null : cms.SignerInfos[0].Certificate?.Subject;
        }

        [DllImport("mssign32.dll", ExactSpelling = true)]
        private static extern int SignerSignEx2(
            uint dwFlags,
            IntPtr pSubjectInfo,
            IntPtr pSignerCert,
            IntPtr pSignatureInfo,
            IntPtr pProviderInfo,
            uint dwTimestampFlags,
            IntPtr pszTimestampAlgorithmOid,
            IntPtr pwszHttpTimeStamp,
            IntPtr psRequest,
            IntPtr pSipData,
            IntPtr ppSignerContext,
            IntPtr pCryptoPolicy,
            IntPtr pReserved);

        [DllImport("mssign32.dll", ExactSpelling = true)]
        private static extern int SignerFreeSignerContext(IntPtr pSignerContext);

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerFileInfo
        {
            public uint CbSize;
            public IntPtr FileName;
            public IntPtr File;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerSubjectInfo
        {
            public uint CbSize;
            public IntPtr Index;
            public uint SubjectChoice;
            public IntPtr FileInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerCertStoreInfo
        {
            public uint CbSize;
            public IntPtr SigningCert;
            public uint CertPolicy;
            public IntPtr CertStore;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerCert
        {
            public uint CbSize;
            public uint CertChoice;
            public IntPtr CertStoreInfo;
            public IntPtr Hwnd;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerSignatureInfo
        {
            public uint CbSize;
            public uint AlgIdHash;
            public uint AttrChoice;
            public IntPtr AttrAuthcode;
            public IntPtr Authenticated;
            public IntPtr Unauthenticated;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SignerSignEx2Params
        {
            public uint Flags;
            public IntPtr SubjectInfo;
            public IntPtr SigningCert;
            public IntPtr SignatureInfo;
            public IntPtr ProviderInfo;
            public uint TimestampFlags;
            public IntPtr AlgorithmOid;
            public IntPtr TimestampUrl;
            public IntPtr CryptAttrs;
            public IntPtr SipData;
            public IntPtr SignerContext;
            public IntPtr CryptoPolicy;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AppxSipClientData
        {
            public IntPtr SignerParams;
            public IntPtr AppxSipState;
        }
    }

    /// <summary>The machine's TrustedPeople certificate store, where the setup trusts the package certificate.</summary>
    public interface ITrustedPeopleStore
    {
        /// <summary>Adds a certificate (public part only).</summary>
        void Add(X509Certificate2 certificate);

        /// <summary>Removes every certificate with this subject; returns how many.</summary>
        int RemoveBySubject(string subject);
    }

    /// <summary>LocalMachine\TrustedPeople (needs administrator rights, which the setup has).</summary>
    public sealed class MachineTrustedPeopleStore : ITrustedPeopleStore
    {
        /// <inheritdoc />
        public void Add(X509Certificate2 certificate)
        {
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            store.Add(certificate);
        }

        /// <inheritdoc />
        public int RemoveBySubject(string subject)
        {
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            var found = store.Certificates.Cast<X509Certificate2>()
                .Where(c => string.Equals(c.Subject, subject, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var c in found)
            {
                store.Remove(c);
            }

            return found.Count;
        }
    }

    /// <summary>
    /// <c>Winhance.exe --explorer-package prepare|remove</c>, run by the setup (elevated, no window): see
    /// <see cref="ExplorerPackage"/>. Writes what it did to a log under ProgramData\Winhance\Logs.
    /// </summary>
    public sealed class ExplorerPackageSetup
    {
        private readonly ITrustedPeopleStore _store;
        private readonly Func<DateTimeOffset> _now;
        private readonly Action<X509Certificate2, string> _sign;

        /// <summary>Initializes a new instance of the <see cref="ExplorerPackageSetup"/> class.</summary>
        public ExplorerPackageSetup(ITrustedPeopleStore store, Func<DateTimeOffset>? now = null, Action<X509Certificate2, string>? sign = null)
        {
            _store = store;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _sign = sign ?? ((cert, path) => ExplorerPackage.Sign(path, cert));
        }

        /// <summary>
        /// When <paramref name="args"/> start with <c>--explorer-package</c>, does it and returns the exit code
        /// (0 = done); otherwise null and the app starts as usual.
        /// </summary>
        public static int? RunIfAsked(string[] args, string appDir)
        {
            if (args.Length == 0 || !string.Equals(args[0], ExplorerPackage.Switch, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var log = new StringBuilder();
            int code;
            try
            {
                var setup = new ExplorerPackageSetup(new MachineTrustedPeopleStore());
                code = (args.Length > 1 ? args[1].ToLowerInvariant() : string.Empty) switch
                {
                    "prepare" => setup.Prepare(appDir, log),
                    "remove" => setup.Remove(log),
                    _ => Fail(log, $"Unknown {ExplorerPackage.Switch} command; use prepare or remove."),
                };
            }
            catch (Exception ex)
            {
                code = Fail(log, ex.Message);
            }

            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Winhance", "Logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "ExplorerPackage.txt"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {string.Join(' ', args)} -> {code}{Environment.NewLine}{log}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the log is a help only
            }

            return code;
        }

        /// <summary>
        /// Signs a fresh copy of the unsigned package with a new certificate and trusts that certificate (any older
        /// one of this package is taken out first). 0 when done or when this install has no package (nothing to do).
        /// </summary>
        public int Prepare(string appDir, StringBuilder log)
        {
            var folder = Path.Combine(appDir, ExplorerPackage.Folder);
            var unsigned = Path.Combine(folder, ExplorerPackage.UnsignedFile);
            if (!File.Exists(unsigned))
            {
                log.AppendLine($"No package at {unsigned}: nothing to do.");
                return 0;
            }

            var signed = Path.Combine(folder, ExplorerPackage.SignedFile);
            File.Copy(unsigned, signed, overwrite: true);

            var removed = _store.RemoveBySubject(ExplorerPackage.Publisher);
            log.AppendLine($"Removed {removed} older certificate(s) of {ExplorerPackage.Publisher}.");

            using var certificate = ExplorerPackage.CreateCertificate(_now());
            _sign(certificate, signed);
            log.AppendLine($"Signed {signed} (certificate {certificate.Thumbprint}).");

            using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
            _store.Add(publicOnly);
            log.AppendLine("Trusted the certificate (LocalMachine\\TrustedPeople); its private key was not kept.");
            return 0;
        }

        /// <summary>Takes the package certificate out of the store (uninstall). Always 0.</summary>
        public int Remove(StringBuilder log)
        {
            var removed = _store.RemoveBySubject(ExplorerPackage.Publisher);
            log.AppendLine($"Removed {removed} certificate(s) of {ExplorerPackage.Publisher}.");
            return 0;
        }

        private static int Fail(StringBuilder log, string message)
        {
            log.AppendLine(message);
            return 1;
        }
    }
}
