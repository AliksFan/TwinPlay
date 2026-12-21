using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace TwinPlay
{
    internal static class AuthenticodePublisher
    {
        private static readonly Guid VerifyAuthenticode = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

        internal static bool IsMicrosoft(FileStream file)
        {
            var action = VerifyAuthenticode;
            var info = new WinTrustFile
            {
                Size = (uint)Marshal.SizeOf(typeof(WinTrustFile)),
                Path = file.Name,
                File = file.SafeFileHandle.DangerousGetHandle()
            };
            var pointer = Marshal.AllocHGlobal(Marshal.SizeOf(info));
            Marshal.StructureToPtr(info, pointer, false);
            var data = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf(typeof(WinTrustData)),
                UIChoice = 2,       // WTD_UI_NONE
                UnionChoice = 1,    // WTD_CHOICE_FILE
                File = pointer,
                StateAction = 1,    // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x00000080 // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            try
            {
                int status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                if (status != 0 || data.StateData == IntPtr.Zero)
                {
                    RoomLog.Write("WEBVIEW2_INSTALL_WINTRUST code=" + status.ToString("X8"));
                    return false;
                }

                // Read the chain WinTrust accepted; the file can carry multiple signatures.
                var provider = WTHelperProvDataFromStateData(data.StateData);
                var signer = provider == IntPtr.Zero ? IntPtr.Zero :
                    WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == IntPtr.Zero)
                    return false;
                var cert = (ProviderCertificate)Marshal.PtrToStructure(leaf, typeof(ProviderCertificate));
                if (cert.Context == IntPtr.Zero)
                    return false;
                using (var publisher = new X509Certificate2(cert.Context))
                    return string.Equals(publisher.GetNameInfo(X509NameType.SimpleName, false),
                        "Microsoft Corporation", StringComparison.Ordinal);
            }
            finally
            {
                if (data.StateData != IntPtr.Zero)
                {
                    data.StateAction = 2; // WTD_STATEACTION_CLOSE
                    WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                }
                Marshal.DestroyStructure(pointer, typeof(WinTrustFile));
                Marshal.FreeHGlobal(pointer);
                GC.KeepAlive(file);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFile
        {
            internal uint Size;
            internal string Path;
            internal IntPtr File;
            internal IntPtr KnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinTrustData
        {
            internal uint Size;
            internal IntPtr PolicyCallbackData;
            internal IntPtr SipClientData;
            internal uint UIChoice;
            internal uint RevocationChecks;
            internal uint UnionChoice;
            internal IntPtr File;
            internal uint StateAction;
            internal IntPtr StateData;
            internal IntPtr UrlReference;
            internal uint ProviderFlags;
            internal uint UIContext;
            internal IntPtr SignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderCertificate
        {
            internal uint Size;
            internal IntPtr Context;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signerIndex,
            [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificateIndex);
    }
}
