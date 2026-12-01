using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal static class WindowsSupportPublisher
{
    public static bool IsTrusted(string executable, string certificateSha256)
    {
        if (!RemoteSupportV3Protocol.ValidFingerprint(certificateSha256)) return false;

        var filePath = Marshal.StringToHGlobalUni(executable);
        var file = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(new TrustFile
            {
                Size = (uint)Marshal.SizeOf<TrustFile>(),
                Path = filePath
            }, file, false);
            var policy = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // Authenticode
            var request = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                Choice = 1, // WTD_CHOICE_FILE
                File = file,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x80 // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var window = new IntPtr(-1);
            try
            {
                if (WinVerifyTrust(window, ref policy, ref request) != 0 || request.State == IntPtr.Zero) return false;

                var provider = WTHelperProvDataFromStateData(request.State);
                var signer = provider == IntPtr.Zero ? IntPtr.Zero :
                    WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                var certificate = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                if (certificate == IntPtr.Zero) return false;
                var context = Marshal.PtrToStructure<ProviderCertificate>(certificate).Context;
                if (context == IntPtr.Zero) return false;
                var verified = Marshal.PtrToStructure<CertificateContext>(context);
                if (verified.Encoded == IntPtr.Zero || verified.Size is 0 or > 65536) return false;
                var encoded = new byte[verified.Size];
                Marshal.Copy(verified.Encoded, encoded, 0, encoded.Length);
                return CryptographicOperations.FixedTimeEquals(SHA256.HashData(encoded), Convert.FromHexString(certificateSha256));
            }
            finally
            {
                if (request.State != IntPtr.Zero)
                {
                    request.StateAction = 2; // WTD_STATEACTION_CLOSE
                    _ = WinVerifyTrust(window, ref policy, ref request);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(file);
            Marshal.FreeHGlobal(filePath);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        public uint Size;
        public IntPtr Path, Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyData, SipData;
        public uint UiChoice, RevocationChecks, Choice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, Url;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext
    {
        public uint EncodingType;
        public IntPtr Encoded;
        public uint Size;
        public IntPtr Information, Store;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificateIndex);
}
