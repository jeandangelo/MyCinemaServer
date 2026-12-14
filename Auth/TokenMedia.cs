using System.Security.Cryptography;
using System.Text;

namespace MyCinemaServer.Auth;

// Token corto para pedir el VIDEO sin cookie.
//
// Por qué existe: el navegador de la PS4 (y algunas teles) baja el video desde
// un proceso de reproducción aparte que NO manda las cookies de la página. La
// página, la API y los subtítulos sí llevan la sesión; el <video> no, y el
// servidor le respondía 401, que el navegador muestra como "formato no
// compatible" (error 4). Visto el 14-dic-2026 en el log de diagnóstico.
//
// El token va en la URL (?k=) y vale SOLO para una película, un usuario y unas
// horas: no sirve para la API ni para otra película. Se firma con HMAC y una
// clave aleatoria que vive en memoria: reiniciar el servidor invalida todos
// (el cliente pide uno nuevo en cada /api/playback/{id}/start).
public sealed class TokenMedia
{
    private static readonly TimeSpan Vigencia = TimeSpan.FromHours(8);
    private readonly byte[] _clave = RandomNumberGenerator.GetBytes(32);

    public string Emitir(int usuarioId, int tmdbId)
    {
        var expira = DateTimeOffset.UtcNow.Add(Vigencia).ToUnixTimeSeconds();
        var datos = $"{usuarioId}.{tmdbId}.{expira}";
        return $"{datos}.{Firmar(datos)}";
    }

    // Devuelve el id de usuario si el token es válido PARA ESTA película.
    public int? Validar(string? token, int tmdbId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var partes = token.Split('.');
        if (partes.Length != 4) return null;
        var datos = $"{partes[0]}.{partes[1]}.{partes[2]}";
        var esperada = Encoding.ASCII.GetBytes(Firmar(datos));
        if (!CryptographicOperations.FixedTimeEquals(esperada, Encoding.ASCII.GetBytes(partes[3]))) return null;
        if (!int.TryParse(partes[0], out var usuarioId) || !int.TryParse(partes[1], out var id) || id != tmdbId) return null;
        if (!long.TryParse(partes[2], out var expira) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expira) return null;
        return usuarioId;
    }

    private string Firmar(string datos) =>
        Convert.ToHexString(HMACSHA256.HashData(_clave, Encoding.ASCII.GetBytes(datos)));
}
