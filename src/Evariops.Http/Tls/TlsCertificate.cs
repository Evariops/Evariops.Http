using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Evariops.Http.Tls;

/// <summary>The certificate of an endpoint, and what its connections agree on with it: the versions of TLS, and the protocols above it.</summary>
public sealed unsafe class TlsCertificate
{
    private const int SetMinimum = 123, SetGroups = 92, SetMode = 33;
    private const int ModeMovingBuffer = 2, ModePartial = 1;
    private const int SetReadAhead = 41;

    internal nint Handle { get; }

    /// <summary>The files, for what does its TLS itself: QUIC.</summary>
    internal string CertificateFile { get; }

    internal string KeyFile { get; }

    /// <summary>Reads the certificate and its key.</summary>
    /// <param name="certificate">The file of the certificate and of those that vouch for it, in PEM.</param>
    /// <param name="key">The file of its private key, in PEM.</param>
    /// <param name="offersHttp2">Whether clients may choose HTTP/2 as well as HTTP/1.1.</param>
    /// <exception cref="InvalidOperationException">OpenSSL does not take them.</exception>
    public TlsCertificate(string certificate, string key, bool offersHttp2)
    {
        CertificateFile = certificate;
        KeyFile = key;
        Handle = OpenSsl.SSL_CTX_new(OpenSsl.TLS_server_method());
        Check(Handle != 0);
        Check(OpenSsl.SSL_CTX_use_certificate_chain_file(Handle, certificate) == 1);
        Check(OpenSsl.SSL_CTX_use_PrivateKey_file(Handle, key, 1) == 1);
        Check(OpenSsl.SSL_CTX_check_private_key(Handle) == 1);
        Check(OpenSsl.SSL_CTX_ctrl(Handle, SetMinimum, OpenSsl.Tls12, 0) == 1);
        fixed (byte* groups = "X25519MLKEM768:X25519:secp384r1\0"u8)
            Check(OpenSsl.SSL_CTX_ctrl(Handle, SetGroups, 0, (nint)groups) == 1);
        OpenSsl.SSL_CTX_ctrl(Handle, SetMode, ModeMovingBuffer | ModePartial, 0);
        OpenSsl.SSL_CTX_ctrl(Handle, SetReadAhead, 1, 0); // a record in one read, not its header then the rest
        OpenSsl.SSL_CTX_set_alpn_select_cb(Handle, &Select, offersHttp2 ? 1 : 0);
    }

    private static void Check(bool isDone)
    {
        if (!isDone)
            throw new InvalidOperationException($"TLS cannot be set up: {OpenSsl.LastError()}.");
    }

    /// <summary>The first of ours that the client has too; a client that has none of them is refused (RFC 7301).</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Select(nint ssl, byte** chosen, byte* chosenLength, byte* offered, uint length, nint offersHttp2)
    {
        const int Accepted = 0, Refused = 2;
        if (offersHttp2 != 0 && Find(offered, length, "h2"u8, chosen, chosenLength))
            return Accepted;
        return Find(offered, length, "http/1.1"u8, chosen, chosenLength) ? Accepted : Refused;
    }

    private static bool Find(byte* offered, uint length, ReadOnlySpan<byte> name, byte** chosen, byte* chosenLength)
    {
        for (uint at = 0; at < length; at += offered[at] + 1u)
        {
            int size = offered[at];
            if (at + 1 + size > length)
                return false;
            if (!new ReadOnlySpan<byte>(offered + at + 1, size).SequenceEqual(name))
                continue;
            *chosen = offered + at + 1;
            *chosenLength = (byte)size;
            return true;
        }

        return false;
    }
}
