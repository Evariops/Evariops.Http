using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not

/// <summary>What signs for a certificate: whatever form its key comes in, by as many threads as there are, and never twice by the same chance.</summary>
public sealed class SignatureTests
{
    private readonly TlsCryptography _awsLc = UnderTest.AwsLc;

    /// <summary>The key of a certificate, in the forms that tools write it in.</summary>
    public static TheoryData<string> Forms => new("ML-DSA-87, its seed", "ML-DSA-87, all of it", "P-384, PKCS 8", "P-384, SEC 1", "RSA, 2048 bits", "RSA, 2048 bits and 3", "RSA, 2056 bits", "RSA, 3072 bits and 17", "RSA, 4096 bits, PKCS 1", "RSA, 8192 bits");

    [Theory]
    [MemberData(nameof(Forms))]
    public void A_key_signs_whatever_form_it_comes_in(string form)
    {
        using X509Certificate2 certificate = Make(form, out TlsProfile profile, out string key);
        using var identity = new ServerIdentity(certificate.ExportCertificatePem(), key, profile, TimeProvider.System);
        for (int i = 0; i < 5; i++)
        {
            byte[] content = RandomNumberGenerator.GetBytes(130), into = new byte[TlsProfile.MostSignature];
            Assert.True(IsRight(certificate, content, into.AsSpan(0, identity.Sign(_awsLc, content, into))));
        }
    }

    private static X509Certificate2 Make(string form, out TlsProfile profile, out string pem)
    {
        CertificateRequest request;
        IDisposable made;
        if (form.StartsWith("ML", StringComparison.Ordinal))
        {
            using MLDsa seed = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
            MLDsa key = form.EndsWith("seed", StringComparison.Ordinal) ? MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa87, seed.ExportMLDsaPrivateSeed()) : MLDsa.ImportMLDsaPrivateKey(MLDsaAlgorithm.MLDsa87, seed.ExportMLDsaPrivateKey());
            (profile, pem, request, made) = (TlsProfile.Strict, key.ExportPkcs8PrivateKeyPem(), new(new X500DistinguishedName("CN=localhost"), key), key);
        }
        else if (form.StartsWith('P'))
        {
            ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            (profile, pem, request, made) = (TlsProfile.Web, form.EndsWith("SEC 1", StringComparison.Ordinal) ? key.ExportECPrivateKeyPem() : key.ExportPkcs8PrivateKeyPem(), new("CN=localhost", key, HashAlgorithmName.SHA384), key);
        }
        else
        {
            int bits = int.Parse(form.AsSpan(5, 4), System.Globalization.CultureInfo.InvariantCulture);
            RSA key = MakeRsa(bits, form.EndsWith("and 3", StringComparison.Ordinal) ? 3 : form.EndsWith("and 17", StringComparison.Ordinal) ? 17 : 65537);
            (profile, pem, request, made) = (TlsProfile.Compatible, form.EndsWith("PKCS 1", StringComparison.Ordinal) ? key.ExportRSAPrivateKeyPem() : key.ExportPkcs8PrivateKeyPem(), new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), key);
        }

        using (made)
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>.NET makes keys of the exponent that everybody has. Some have another: it is put in the place of that one.</summary>
    private static RSA MakeRsa(int bits, int exponent)
    {
        for (RSA key = RSA.Create(bits); ; key = RSA.Create(bits))
        {
            RSAParameters all = key.ExportParameters(includePrivateParameters: true);
            BigInteger p = new(all.P, isUnsigned: true, isBigEndian: true), q = new(all.Q, isUnsigned: true, isBigEndian: true), phi = (p - 1) * (q - 1), e = exponent;
            if (exponent == 65537)
                return key;
            if (!BigInteger.GreatestCommonDivisor(e, phi).IsOne)
            {
                key.Dispose();
                continue;
            }

            BigInteger d = 1; // its inverse: the exponent is small, and one of so few multiples of phi is one less than what it divides
            for (BigInteger k = 1; ; k++)
            {
                if (((k * phi) + 1) % e != 0)
                    continue;
                d = ((k * phi) + 1) / e;
                break;
            }

            (all.Exponent, all.D, all.DP, all.DQ) = ([(byte)exponent], Bytes(d, all.Modulus!.Length), Bytes(d % (p - 1), all.P!.Length), Bytes(d % (q - 1), all.Q!.Length));
            key.ImportParameters(all);
            return key;
        }

        static byte[] Bytes(BigInteger number, int length)
        {
            byte[] bytes = number.ToByteArray(isUnsigned: true, isBigEndian: true);
            return [.. new byte[length - bytes.Length], .. bytes];
        }
    }

    private static bool IsRight(X509Certificate2 certificate, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        using RSA? numbers = certificate.GetRSAPublicKey();
        using ECDsa? point = certificate.GetECDsaPublicKey();
        using MLDsa? lattice = certificate.GetMLDsaPublicKey();
        return numbers?.VerifyData(content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss) ?? point?.VerifyData(content, signature, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence)
            ?? lattice!.VerifyData(content, signature);
    }

    /// <summary>
    /// Two signatures of ECDSA by the same chance tell the private key to everybody. Of one content, by all threads at once, none has the point of another; and all are right, those whose numbers are short
    /// among them, one in a hundred.
    /// </summary>
    [Fact]
    public void No_two_signatures_of_ECDSA_are_by_the_same_chance()
    {
        const int Count = 3000;
        using X509Certificate2 certificate = Make("P-384, PKCS 8", out TlsProfile profile, out string key);
        using var identity = new ServerIdentity(certificate.ExportCertificatePem(), key, profile, TimeProvider.System);
        byte[] content = RandomNumberGenerator.GetBytes(130);
        var points = new System.Collections.Concurrent.ConcurrentDictionary<BigInteger, int>();
        var lengths = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        Parallel.For(0, Count, i =>
        {
            byte[] into = new byte[TlsProfile.MostSignature];
            int length = identity.Sign(_awsLc, content, into);
            Assert.True(points.TryAdd(new AsnReader(into.AsMemory(0, length), AsnEncodingRules.DER).ReadSequence().ReadInteger(), i));
            lengths.TryAdd(length, i);
            if (i % 4 == 0 || length < 101)
                Assert.True(IsRight(certificate, content, into.AsSpan(0, length)));
        });
        Assert.Equal(Count, points.Count);
        Assert.InRange(lengths.Count, 3, 10);
    }

    /// <summary>The others too are never the same: RSA-PSS by its salt, and ML-DSA as FIPS 204 would have it (3.4), for a machine that errs not to tell its key.</summary>
    [Theory]
    [InlineData("RSA, 2048 bits")]
    [InlineData("ML-DSA-87, its seed")]
    [InlineData("ML-DSA-87, all of it")]
    public void No_two_signatures_are_the_same(string form)
    {
        using X509Certificate2 certificate = Make(form, out TlsProfile profile, out string key);
        using var identity = new ServerIdentity(certificate.ExportCertificatePem(), key, profile, TimeProvider.System);
        byte[] content = RandomNumberGenerator.GetBytes(130);
        var all = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            byte[] into = new byte[TlsProfile.MostSignature];
            all.Add(Convert.ToHexString(into, 0, identity.Sign(_awsLc, content, into)));
        }

        Assert.Equal(100, all.Count);
    }

    /// <summary>A certificate is renewed while connections still sign by the one before: each has its signature, or is told that it is over. Nobody signs by memory that was given back.</summary>
    [Fact]
    public async Task One_that_is_ended_while_it_signs()
    {
        using X509Certificate2 certificate = Make("P-384, PKCS 8", out TlsProfile profile, out string key), whole = X509Certificate2.CreateFromPem(certificate.ExportCertificatePem(), key);
        for (int round = 0; round < 50; round++)
        {
            TlsSigner signer = _awsLc.NewSigner(whole, profile);
            int signed = 0;
            Task[] all = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                byte[] content = RandomNumberGenerator.GetBytes(130), into = new byte[TlsProfile.MostSignature];
                while (true)
                {
                    int length;
                    try
                    {
                        length = signer.Sign(content, into);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    Assert.True(IsRight(certificate, content, into.AsSpan(0, length)));
                    Interlocked.Increment(ref signed);
                }
            }))];
            while (Volatile.Read(ref signed) < 4 && !Array.Exists(all, static t => t.IsCompleted)) // one that is over already has failed
                await Task.Yield();
            signer.Dispose();
            signer.Dispose();
            await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }
}
