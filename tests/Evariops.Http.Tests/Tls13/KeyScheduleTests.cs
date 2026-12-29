using System.Security.Cryptography;
using Evariops.Http.Tls13;

namespace Evariops.Http.Tests.Tls13;

/// <summary>The secrets of the handshake that RFC 8448 writes down (section 3), from the messages of its two ends and what they share.</summary>
public sealed class KeyScheduleTests
{
    private const string ClientHello =
        "010000c00303cb34ecb1e78163ba1c38c6dacb196a6dffa21a8d9912ec18a2ef6283024dece7000006130113031302010000910000000b0009000006736572766572ff01000100000a0014"
        + "0012001d0017001800190100010101020103010400230000003300260024001d002099381de560e4bd43d23d8e435a7dbafeb3c06e51c13cae4d5413691e529aaf2c002b0003020304000d"
        + "0020001e040305030603020308040805080604010501060102010402050206020202002d00020101001c00024001";

    private const string ServerHello =
        "020000560303a6af06a4121860dc5e6e60249cd34c95930c8ac5cb1434dac155772ed3e2692800130100002e00330024001d0020c9828876112095fe66762bdbf7c672e156d6cc253b833d"
        + "f1dd69b1b04e751f0f002b00020304";

    private const string EncryptedExtensions =
        "080000240022000a00140012001d00170018001901000101010201030104001c0002400100000000";

    private const string Certificate =
        "0b0001b9000001b50001b0308201ac30820115a003020102020102300d06092a864886f70d01010b0500300e310c300a06035504031303727361301e170d3136303733303031323335395a"
        + "170d3236303733303031323335395a300e310c300a0603550403130372736130819f300d06092a864886f70d010101050003818d0030818902818100b4bb498f8279303d980836399b36c6"
        + "988c0c68de55e1bdb826d3901a2461eafd2de49a91d015abbc9a95137ace6c1af19eaa6af98c7ced43120998e187a80ee0ccb0524b1b018c3e0b63264d449a6d38e22a5fda430846748030"
        + "530ef0461c8ca9d9efbfae8ea6d1d03e2bd193eff0ab9a8002c47428a6d35a8d88d79f7f1e3f0203010001a31a301830090603551d1304023000300b0603551d0f0404030205a0300d0609"
        + "2a864886f70d01010b05000381810085aad2a0e5b9276b908c65f73a7267170618a54c5f8a7b337d2df7a594365417f2eae8f8a58c8f8172f9319cf36b7fd6c55b80f21a03015156726096"
        + "fd335e5e67f2dbf102702e608ccae6bec1fc63a42a99be5c3eb7107c3c54e9b9eb2bd5203b1c3b84e0a8b2f759409ba3eac9d91d402dcc0cc8f8961229ac9187b42b4de10000";

    private const string CertificateVerify =
        "0f000084080400805a747c5d88fa9bd2e55ab085a61015b7211f824cd484145ab3ff52f1fda8477b0b7abc90db78e2d33a5c141a078653fa6bef780c5ea248eeaaa785c4f394cab6d30bbe"
        + "8d4859ee511f602957b15411ac027671459e46445c9ea58c181e818e95b8c3fb0bf3278409d3be152a3da5043e063dda65cdf5aea20d53dfacd42f74f3";

    private const string ServerFinished =
        "140000209b9b141d906337fbd2cbdce71df4deda4ab42c309572cb7fffee5454b78f0718";

    private const string ClientFinished =
        "14000020a8ec436d677634ae525ac1fcebe11a039ec17694fac6e98527b642f2edd5ce61";

    private const string Shared =
        "8bd4054fb55b9d63fdfbacf9f04b9f0d35e6d63f537563efd46272900f89492d";

    private const string ClientHandshake =
        "b3eddb126e067f35a780b3abf45e2d8f3b1a950738f52e9600746a0e27a55a21";

    private const string ServerHandshake =
        "b67b7d690cc16c4e75e54213cb2d37b4e9c912bcded9105d42befd59d391ad38";

    private const string ClientApplication =
        "9e40646ce79a7f9dc05af8889bce6552875afa0b06df0087f792ebb7c17504a5";

    private const string ServerApplication =
        "a11af9f05531f856ad47116b45a950328204b4f44bfb6b3a4b4f1f3fcb631643";

    private const string HandshakeKey =
        "3fce516009c21727d0f2e4e86ee403bc";

    private const string HandshakeIv =
        "5d313eb2671276ee13000b30";

    [Fact]
    public void The_secrets_are_those_of_the_RFC()
    {
        using var keys = new KeySchedule(HashAlgorithmName.SHA256);
        byte[] client = new byte[32], server = new byte[32], proof = new byte[32], key = new byte[16], iv = new byte[12];
        keys.Add(Convert.FromHexString(ClientHello));
        keys.Add(Convert.FromHexString(ServerHello));
        keys.EnterHandshake(Convert.FromHexString(Shared), client, server);
        Assert.Equal((ClientHandshake, ServerHandshake), (Convert.ToHexStringLower(client), Convert.ToHexStringLower(server)));

        KeySchedule.ExpandLabel(HashAlgorithmName.SHA256, server, "key"u8, default, key);
        KeySchedule.ExpandLabel(HashAlgorithmName.SHA256, server, "iv"u8, default, iv);
        Assert.Equal((HandshakeKey, HandshakeIv), (Convert.ToHexStringLower(key), Convert.ToHexStringLower(iv)));

        foreach (string message in (string[])[EncryptedExtensions, Certificate, CertificateVerify])
            keys.Add(Convert.FromHexString(message));
        keys.Finish(server, proof);
        Assert.Equal(ServerFinished, "14000020" + Convert.ToHexStringLower(proof));
        keys.Add(Convert.FromHexString(ServerFinished));
        keys.Finish(client, proof);
        Assert.Equal(ClientFinished, "14000020" + Convert.ToHexStringLower(proof));

        keys.EnterApplication(client, server);
        Assert.Equal((ClientApplication, ServerApplication), (Convert.ToHexStringLower(client), Convert.ToHexStringLower(server)));
    }
}
