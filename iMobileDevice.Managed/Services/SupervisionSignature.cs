namespace iMobileDevice.Managed.Services;

using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>Encodes the attached CMS SignedData envelope accepted by MCInstall (RFC 5652 section 5).</summary>
internal static class SupervisionSignature
{
    internal static byte[] Sign(X509Certificate2 certificate, byte[] content)
    {
        const string data = "1.2.840.113549.1.7.1", sha256 = "2.16.840.1.101.3.4.2.1";
        using var rsa = certificate.GetRSAPrivateKey();
        using var ec = rsa == null ? certificate.GetECDsaPrivateKey() : null;
        byte[] signature = rsa?.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            ?? ec?.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
            ?? throw new ArgumentException("Expected a supervision certificate with its RSA or EC private key.");
        var writer = new AsnWriter(AsnEncodingRules.DER);
        var context = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2"); // signedData
            using (writer.PushSequence(context))
            using (writer.PushSequence())
            {
                writer.WriteInteger(1);
                using (writer.PushSetOf()) Algorithm(sha256);
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier(data);
                    using (writer.PushSequence(context)) writer.WriteOctetString(content);
                }
                using (writer.PushSetOf(context)) writer.WriteEncodedValue(certificate.RawData);
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteInteger(1);
                    using (writer.PushSequence())
                    {
                        writer.WriteEncodedValue(certificate.IssuerName.RawData);
                        writer.WriteInteger(new BigInteger(certificate.GetSerialNumber(), isUnsigned: true));
                    }
                    Algorithm(sha256);
                    if (rsa != null) Algorithm("1.2.840.113549.1.1.1", withNull: true);
                    else Algorithm("1.2.840.10045.4.3.2");
                    writer.WriteOctetString(signature);
                }
            }
        }
        return writer.Encode();

        void Algorithm(string oid, bool withNull = false)
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(oid);
                if (withNull) writer.WriteNull();
            }
        }
    }
}
