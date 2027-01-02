using DrishtiRemote.Core.Security;

namespace DrishtiRemote.Tests.Security;

public class SrpTests
{
    [Fact]
    public void Handshake_DerivesMatchingSessionKeys()
    {
        var hostVerifier = Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345");
        var host = new SrpHostSession(hostVerifier);
        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");

        var m1 = client.ComputeProof(host.Salt, host.B);

        Assert.True(host.VerifyClientProof(client.A, m1));
        Assert.True(client.VerifyHostProof(host.HostEvidence));
        Assert.Equal(host.SessionKey, client.SessionKey);
        Assert.Equal(32, host.SessionKey.Length);
    }

    [Fact]
    public void Handshake_WrongSecret_IsRejected()
    {
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "CORRECT234"));
        var client = new SrpClientSession(Srp.DefaultIdentity, "WRONG2345");

        var m1 = client.ComputeProof(host.Salt, host.B);

        Assert.False(host.VerifyClientProof(client.A, m1));
        Assert.Throws<InvalidOperationException>(() => _ = host.HostEvidence);
        Assert.Throws<InvalidOperationException>(() => _ = host.SessionKey);
    }

    [Fact]
    public void Handshake_TamperedClientEvidence_IsRejected()
    {
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345"));
        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");
        var m1 = client.ComputeProof(host.Salt, host.B);
        m1[0] ^= 0xFF;

        Assert.False(host.VerifyClientProof(client.A, m1));
    }

    [Fact]
    public void Handshake_TamperedHostEvidence_FailsVerification()
    {
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345"));
        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");
        var m1 = client.ComputeProof(host.Salt, host.B);
        Assert.True(host.VerifyClientProof(client.A, m1));

        var hostEvidence = host.HostEvidence;
        hostEvidence[^1] ^= 0x01;

        Assert.False(client.VerifyHostProof(hostEvidence));
    }

    [Fact]
    public void StoredVerifier_CanBeReusedAcrossSessions_WithFreshEphemeralKeys()
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "unattended-passphrase");

        var host1 = new SrpHostSession(verifier);
        var host2 = new SrpHostSession(verifier);
        Assert.Equal(host1.Salt, host2.Salt);
        Assert.NotEqual(host1.B, host2.B);

        var client1 = new SrpClientSession(Srp.DefaultIdentity, "unattended-passphrase");
        var client2 = new SrpClientSession(Srp.DefaultIdentity, "unattended-passphrase");
        Assert.NotEqual(client1.A, client2.A);

        var m1 = client1.ComputeProof(host1.Salt, host1.B);
        Assert.True(host1.VerifyClientProof(client1.A, m1));
        Assert.True(client1.VerifyHostProof(host1.HostEvidence));

        var m2 = client2.ComputeProof(host2.Salt, host2.B);
        Assert.True(host2.VerifyClientProof(client2.A, m2));
        Assert.True(client2.VerifyHostProof(host2.HostEvidence));

        Assert.NotEqual(host1.SessionKey, host2.SessionKey);
    }

    [Fact]
    public void SessionKeyDerivation_ProducesDistinctDirectionalKeys()
    {
        var key = new byte[32];
        Random.Shared.NextBytes(key);

        var (c2h, h2c) = Srp.DeriveSessionKeys(key);
        var again = Srp.DeriveSessionKeys(key);

        Assert.Equal(32, c2h.Length);
        Assert.Equal(32, h2c.Length);
        Assert.NotEqual(c2h, h2c);
        Assert.Equal(c2h, again.ControllerToHostKey);
        Assert.Equal(h2c, again.HostToControllerKey);
    }

    [Fact]
    public void ClientProof_CannotBeComputedTwice()
    {
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345"));
        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");
        client.ComputeProof(host.Salt, host.B);

        Assert.Throws<InvalidOperationException>(() => client.ComputeProof(host.Salt, host.B));
    }

    [Fact]
    public void PublicKeys_ArePaddedToGroupSize()
    {
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345"));
        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");

        Assert.Equal(256, host.B.Length);
        Assert.Equal(256, client.A.Length);
    }

    [Fact]
    public void OrderTwoSubgroupPublicValues_AreRejected()
    {
        var nMinusOne = Srp.Pad(Srp.N - 1);
        var host = new SrpHostSession(Srp.CreateVerifier(Srp.DefaultIdentity, "ABCD2345"));
        Assert.False(host.VerifyClientProof(nMinusOne, new byte[32]));

        var client = new SrpClientSession(Srp.DefaultIdentity, "ABCD2345");
        Assert.Throws<InvalidOperationException>(() => client.ComputeProof(host.Salt, nMinusOne));

        Assert.Throws<ArgumentException>(() => new SrpHostSession(new SrpVerifier(host.Salt, nMinusOne)));
    }

    [Fact]
    public void Pbkdf2Verifier_RoundTripsAndRejectsInvalidKdfOrIterations()
    {
        var salt = new byte[16];
        for (var i = 0; i < salt.Length; i++)
        {
            salt[i] = (byte)(i + 3);
        }

        var verifier = Srp.CreateVerifier(
            Srp.DefaultIdentity,
            "correct horse battery staple",
            salt,
            Srp.KdfPbkdf2Sha256V1,
            Srp.MinPbkdf2Iterations);

        Assert.Equal(Srp.KdfPbkdf2Sha256V1, verifier.Kdf);
        Assert.Equal(Srp.MinPbkdf2Iterations, verifier.KdfIterations);
        Assert.True(Srp.VerifySecret(verifier, Srp.DefaultIdentity, "correct horse battery staple"));
        Assert.False(Srp.VerifySecret(verifier, Srp.DefaultIdentity, "wrong"));

        var legacy = Srp.CreateVerifier(Srp.DefaultIdentity, "correct horse battery staple", salt, Srp.KdfSha256V1);
        Assert.NotEqual(legacy.Verifier, verifier.Verifier);

        var host = new SrpHostSession(verifier);
        var client = new SrpClientSession(Srp.DefaultIdentity, "correct horse battery staple");
        var m1 = client.ComputeProof(host.Salt, host.B, verifier.Kdf, verifier.KdfIterations);
        Assert.True(host.VerifyClientProof(client.A, m1));
        Assert.True(client.VerifyHostProof(host.HostEvidence));
        Assert.Equal(client.SessionKey, host.SessionKey);

        Assert.Throws<ArgumentException>(() => Srp.CreateVerifier(Srp.DefaultIdentity, "secret", salt, Srp.KdfPbkdf2Sha256V1, 100));
        Assert.Throws<ArgumentException>(() => Srp.CreateVerifier(Srp.DefaultIdentity, "secret", salt, "unknown-kdf", 0));
    }
}
