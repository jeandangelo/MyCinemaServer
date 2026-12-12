using System.Security.Cryptography;

namespace MyCinemaServer.Auth;

// PBKDF2 con EXACTAMENTE los mismos parámetros que Core/PasswordHasher.cs de la
// app WPF (SHA256, 100.000 iteraciones, salt 16 bytes, hash 32, base64). Así un
// mismo verificador sirve para los perfiles de MyCinema (dueño) y para las
// cuentas de invitados que viven en la base propia del servidor.
// Duplicación deliberada: el ecosistema se integra por datos, no por código.
public static class Contrasenas
{
    private const int TamanoSalt = 16;
    private const int TamanoHash = 32;
    private const int Iteraciones = 100_000;

    public static (string Hash, string Salt) Hashear(string contrasena)
    {
        var salt = RandomNumberGenerator.GetBytes(TamanoSalt);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            contrasena, salt, Iteraciones, HashAlgorithmName.SHA256, TamanoHash);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public static bool Verificar(string contrasena, string? hashGuardado, string? saltGuardado)
    {
        if (string.IsNullOrEmpty(hashGuardado) || string.IsNullOrEmpty(saltGuardado))
            return false;
        try
        {
            var salt = Convert.FromBase64String(saltGuardado);
            var hash = Rfc2898DeriveBytes.Pbkdf2(
                contrasena, salt, Iteraciones, HashAlgorithmName.SHA256, TamanoHash);
            // Tiempo fijo: no filtrar por cuánto tarda la comparación.
            return CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(hashGuardado));
        }
        catch (FormatException) { return false; }
    }

    // Se gasta el mismo trabajo cuando el usuario no existe. Sin esto, un
    // login con usuario inexistente responde al instante y uno con usuario
    // real tarda ~100 ms: el tiempo delataría qué nombres existen.
    private static readonly (string Hash, string Salt) Senuelo = Hashear("senuelo");
    public static void GastarTiempo(string contrasena) => Verificar(contrasena, Senuelo.Hash, Senuelo.Salt);
}
