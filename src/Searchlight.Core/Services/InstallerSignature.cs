using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Searchlight.Core.Services;

/// <summary>
/// Decides whether an update installer may run: it must carry an intact Authenticode signature made
/// with the publisher's own code-signing certificate (pinned by thumbprint). The certificate is a
/// private one, so Windows does not trust its root; that is accepted here because the pin, not the
/// Windows trust store, says who the publisher is. A missing, broken or foreign signature is refused.
/// </summary>
public static class InstallerSignature
{
    /// <summary>Maykol Alberto Luis Nunez, code signing (created 2026-12-11, valid to 2036).</summary>
    public static readonly IReadOnlyList<string> PublisherThumbprints =
    [
        "7A7BE89A2C97FDD69BFAB4FBC299C63E881B9A89"
    ];

    public enum Result
    {
        Trusted,
        NotSigned,
        Tampered,
        OtherPublisher,
        CannotCheck
    }

    public static Result Check(string path, IReadOnlyList<string>? thumbprints = null)
    {
        thumbprints ??= PublisherThumbprints;
        if (!OperatingSystem.IsWindows())
        {
            return Result.CannotCheck;
        }

        var status = VerifyFile(path);
        switch (status)
        {
            case 0:
            case CERT_E_UNTRUSTEDROOT: // private certificate: the digest checked out, the root is ours
            case CERT_E_CHAINING:
                break;
            case TRUST_E_NOSIGNATURE:
            case TRUST_E_SUBJECT_FORM_UNKNOWN:
            case TRUST_E_PROVIDER_UNKNOWN:
                return Result.NotSigned;
            case TRUST_E_BAD_DIGEST:
            case TRUST_E_CERT_SIGNATURE:
                return Result.Tampered;
            default:
                return Result.CannotCheck;
        }

        try
        {
#pragma warning disable SYSLIB0057 // reads the signer certificate of a signed file; no other API does
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return thumbprints.Any(t => string.Equals(t, signer.Thumbprint, StringComparison.OrdinalIgnoreCase))
                ? Result.Trusted
                : Result.OtherPublisher;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return Result.NotSigned;
        }
    }

    private const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);
    private const int TRUST_E_SUBJECT_FORM_UNKNOWN = unchecked((int)0x800B0003);
    private const int TRUST_E_PROVIDER_UNKNOWN = unchecked((int)0x800B0001);
    private const int TRUST_E_BAD_DIGEST = unchecked((int)0x80096010);
    private const int TRUST_E_CERT_SIGNATURE = unchecked((int)0x80096004);
    private const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
    private const int CERT_E_CHAINING = unchecked((int)0x800B010A);

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private static int VerifyFile(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path
        };
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,   // WTD_REVOKE_NONE: offline, no network during the check
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 0,         // WTD_STATEACTION_IGNORE
                dwProvFlags = 0x00000040   // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var action = GenericVerifyV2;
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
