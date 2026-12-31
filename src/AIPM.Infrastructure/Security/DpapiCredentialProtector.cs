using System.Security.Cryptography;
using System.Text;
using AIPM.Core.Contracts;

namespace AIPM.Infrastructure.Security;

/// <summary>
/// Protege credenciais com DPAPI (Data Protection API do Windows), escopo
/// CurrentUser: só o usuário logado consegue descriptografar. Nunca grava
/// chaves em texto puro.
/// </summary>
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    public byte[] Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return Array.Empty<byte>();
        var bytes = Encoding.UTF8.GetBytes(plainText);
        return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
    }

    public string Unprotect(byte[] protectedData)
    {
        if (protectedData is null || protectedData.Length == 0) return string.Empty;
        var bytes = ProtectedData.Unprotect(protectedData, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }
}
