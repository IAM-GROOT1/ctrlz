// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CtrlZ.Core.WingetData;

/// <summary>
/// Pins winget's catalog file to Microsoft. Windows' own check (WinVerifyTrust) accepts any trusted
/// root, including one a company proxy or other software has added; this also requires the signer
/// to be Microsoft Corporation and its chain to end at a Microsoft root.
/// </summary>
public static class MicrosoftSignature
{
    /// <summary>Microsoft Root Certificate Authority 2011 and 2010 (SHA-1 thumbprints).</summary>
    private static readonly HashSet<string> MicrosoftRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "8F43288AD272F3103B6FB1428485EA3014C0BCFE",
        "3B1EFD3A66EA28B16697394703A72CA340A05BD5"
    };

    public static bool ChainsToMicrosoftRoot(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // The signer of a signed file, not a certificate file being loaded.
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            if (!IsMicrosoftCorporation(signer.SubjectName))
            {
                return false;
            }

            using var chain = new X509Chain();
            // Like the check of installers, this asks no revocation server; it only walks to the root.
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
            if (!chain.Build(signer))
            {
                return false;
            }

            var root = chain.ChainElements[^1].Certificate;
            return MicrosoftRoots.Contains(root.Thumbprint);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Both CN and O are exactly "Microsoft Corporation".</summary>
    internal static bool IsMicrosoftCorporation(X500DistinguishedName name)
    {
        string? Part(string oid) => name.EnumerateRelativeDistinguishedNames()
            .Where(p => p.GetSingleElementType().Value == oid)
            .Select(p => p.GetSingleElementValue())
            .FirstOrDefault();

        return Part("2.5.4.3") == "Microsoft Corporation" && Part("2.5.4.10") == "Microsoft Corporation";
    }
}
