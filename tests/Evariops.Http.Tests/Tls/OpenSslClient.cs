using System.Runtime.InteropServices;
using System.Text;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// A client that is not ours, to agree with: the system's OpenSSL, over bytes in memory. .NET's own client is the same library, and does not let its groups be
/// chosen. It checks the certificate and its name.
/// </summary>
internal sealed class OpenSslClient : IDisposable
{
    private const int SetGroups = 92, SetSchemes = 98, SetMinimum = 123, SetName = 55, Verify = 1, WantRead = 2, ZeroReturn = 6;

    [DllImport(OpenSsl.Ssl)] private static extern nint TLS_client_method();
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_CTX_new(nint method);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_new(nint context);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_free(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_set_bio(nint ssl, nint read, nint write);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_do_handshake(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_shutdown(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_get_error(nint ssl, int result);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_CTX_free(nint context);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_CTX_set_ciphersuites(nint context, byte[] names);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_CTX_load_verify_locations(nint context, byte[] file, nint directory);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_CTX_set_verify(nint context, int mode, nint callback);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_CTX_ctrl(nint context, int command, CLong number, byte[] text);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_ctrl(nint ssl, int command, CLong number, byte[] text);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set1_host(nint ssl, byte[] name);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_alpn_protos(nint ssl, byte[] names, uint length);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_get0_alpn_selected(nint ssl, out nint name, out uint length);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_set_connect_state(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_read(nint ssl, byte[] into, int length);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_write(nint ssl, byte[] from, int length);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_key_update(nint ssl, int isAsked);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_get1_session(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_session(nint ssl, nint session);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_session_reused(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_get0_group_name(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_SESSION_is_resumable(nint session);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_SESSION_free(nint session);
    [DllImport(OpenSsl.Crypto)] private static extern nint BIO_s_mem();
    [DllImport(OpenSsl.Crypto)] private static extern nint BIO_new(nint method);
    [DllImport(OpenSsl.Crypto)] private static extern CULong ERR_get_error();
    [DllImport(OpenSsl.Crypto)] private static extern void ERR_clear_error();
    [DllImport(OpenSsl.Crypto)] private static extern void ERR_error_string_n(CULong error, byte[] into, nuint length);
    [DllImport(OpenSsl.Crypto)] private static extern int BIO_read(nint bio, byte[] into, int length);
    [DllImport(OpenSsl.Crypto)] private static extern int BIO_write(nint bio, byte[] from, int length);

    private readonly nint _context, _ssl, _in, _out;

    /// <param name="certificateFile">The one that the client trusts.</param>
    /// <param name="groups">Its groups, as OpenSSL names them. It has a key for the first alone, or for those that a star begins.</param>
    /// <param name="suites">Its suites.</param>
    /// <param name="protocols">The protocols above.</param>
    /// <param name="schemes">How it lets a server sign.</param>
    /// <param name="host">The host that it asks for, and that the certificate has to be of.</param>
    public OpenSslClient(string certificateFile, string groups = "MLKEM1024", string suites = "TLS_AES_256_GCM_SHA384", string[]? protocols = null, string? schemes = null, string host = "localhost")
    {
        _context = SSL_CTX_new(TLS_client_method());
        Check(SSL_CTX_ctrl(_context, SetMinimum, new CLong(0x0304), null!) == 1);
        Check(SSL_CTX_ctrl(_context, SetGroups, new CLong(0), Text(groups)) == 1);
        Check(SSL_CTX_set_ciphersuites(_context, Text(suites)) == 1);
        if (schemes is not null)
            Check(SSL_CTX_ctrl(_context, SetSchemes, new CLong(0), Text(schemes)) == 1);
        Check(SSL_CTX_load_verify_locations(_context, Text(certificateFile), 0) == 1);
        SSL_CTX_set_verify(_context, Verify, 0);
        _ssl = SSL_new(_context);
        Check(SSL_ctrl(_ssl, SetName, new CLong(0), Text(host)) == 1);
        Check(SSL_set1_host(_ssl, Text(host)) == 1);
        if (protocols is not null)
        {
            byte[] names = [.. protocols.SelectMany(static p => (byte[])[(byte)p.Length, .. Encoding.ASCII.GetBytes(p)])];
            Check(SSL_set_alpn_protos(_ssl, names, (uint)names.Length) == 0);
        }

        (_in, _out) = (BIO_new(BIO_s_mem()), BIO_new(BIO_s_mem()));
        SSL_set_bio(_ssl, _in, _out);
        SSL_set_connect_state(_ssl);
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text + "\0");

    private static string LastError()
    {
        var text = new byte[256];
        ERR_error_string_n(ERR_get_error(), text, (nuint)text.Length);
        ERR_clear_error();
        return Encoding.UTF8.GetString(text).TrimEnd('\0');
    }

    private static void Check(bool isDone)
    {
        if (!isDone)
            throw new InvalidOperationException($"OpenSSL: {LastError()}.");
    }

    /// <summary>The key exchange that it agreed on, as OpenSSL names it.</summary>
    public string? Group => Marshal.PtrToStringAnsi(SSL_get0_group_name(_ssl));

    public string Protocol
    {
        get
        {
            SSL_get0_alpn_selected(_ssl, out nint name, out uint length);
            return length == 0 ? "" : Marshal.PtrToStringAnsi(name, (int)length);
        }
    }

    /// <summary>Goes on with the handshake. False: it waits for the server.</summary>
    public bool Shake()
    {
        ERR_clear_error();
        int result = SSL_do_handshake(_ssl);
        return result == 1 || (SSL_get_error(_ssl, result) == WantRead ? false : throw new IOException($"The client refuses: {LastError()}."));
    }

    public void Receive(byte[] records) => Check(records.Length == 0 || BIO_write(_in, records, records.Length) == records.Length);

    public byte[] Take()
    {
        var bytes = new byte[64 * 1024];
        int length = BIO_read(_out, bytes, bytes.Length);
        return length > 0 ? bytes[..length] : [];
    }

    public void Write(byte[] text) => Check(SSL_write(_ssl, text, text.Length) == text.Length);

    /// <summary>All that has come and was not read.</summary>
    public byte[] Read()
    {
        var all = new List<byte>();
        var bytes = new byte[64 * 1024];
        ERR_clear_error();
        int length;
        while ((length = SSL_read(_ssl, bytes, bytes.Length)) > 0)
            all.AddRange(bytes.AsSpan(0, length));
        int reason = SSL_get_error(_ssl, length);
        HasServerEnded = reason == ZeroReturn;
        return HasServerEnded || reason == WantRead ? [.. all] : throw new IOException($"The client refuses: {LastError()}.");
    }

    /// <summary>Whether the server said that nothing more comes.</summary>
    public bool HasServerEnded { get; private set; }

    /// <summary>Whether the server goes on with the session that this was given, and showed no certificate.</summary>
    public bool IsResumed => SSL_session_reused(_ssl) == 1;

    /// <summary>Goes on with the last session that another client was given by the server, and has read.</summary>
    public void Resume(OpenSslClient other)
    {
        nint session = SSL_get1_session(other._ssl);
        Check(session != 0 && SSL_SESSION_is_resumable(session) == 1);
        Check(SSL_set_session(_ssl, session) == 1);
        SSL_SESSION_free(session); // it has its own hold of it
    }

    /// <summary>Goes on with its next key from what it writes next on, and may ask the server to do so too.</summary>
    public void UpdateKey(bool asksServer) => Check(SSL_key_update(_ssl, asksServer ? 1 : 0) == 1);

    /// <summary>Says that nothing more comes.</summary>
    public void End() => Check(SSL_shutdown(_ssl) >= 0);

    public void Dispose()
    {
        SSL_free(_ssl);
        SSL_CTX_free(_context);
    }
}
