namespace FTBELauncher.Services;

/// <summary>
/// The account identity that is allowed to sign role assignments.
/// Only the matching private key on the owner's computer can produce this
/// AccountId; a copied public key or nickname is not enough.
/// </summary>
public static class OwnerIdentityDefaults
{
    public const string AccountId = "31febb63aa865b5dc436a4e73d1f7844";

    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEWAI5AlZoOrYHliMpr5TrsQK1RtG50jeNzoKzxpu1z5RWHB2Eu+7PNA0uHb01B+N5xRBCjGcoO0FSsgRs0nJ7yA==";
}
