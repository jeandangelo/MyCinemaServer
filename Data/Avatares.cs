namespace MyCinemaServer.Data;

// Fotos de perfil. Se guardan como archivos junto a la base del servidor
// (avatars/{usuarioId}.{ext}), no dentro del SQLite: así se sirven como
// archivo con rangos y caché sin cargarlas en memoria.
//
// Del dueño se usa, si no subió una desde la web, la foto que eligió en la
// app de escritorio (UserProfile.AvatarPath).
public sealed class Avatares
{
    public const int TamanoMaximo = 3 * 1024 * 1024;
    private static readonly string[] Extensiones = [".jpg", ".png", ".webp"];

    private readonly string _carpeta;

    public Avatares(ServidorDb servidorDb)
    {
        _carpeta = Path.Combine(Path.GetDirectoryName(servidorDb.DbPath)!, "avatars");
        Directory.CreateDirectory(_carpeta);
    }

    public string? RutaDe(int usuarioId) =>
        Extensiones.Select(e => Path.Combine(_carpeta, $"{usuarioId}{e}")).FirstOrDefault(File.Exists);

    // El tipo se decide por los PRIMEROS BYTES del archivo, no por el nombre
    // ni por el Content-Type que manda el navegador: ambos los controla quien
    // sube. Si no es JPEG, PNG o WebP de verdad, se rechaza.
    public static string? TipoReal(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }

    public async Task GuardarAsync(int usuarioId, byte[] datos, string extension)
    {
        Borrar(usuarioId); // puede cambiar de .png a .jpg: no dejar dos
        await File.WriteAllBytesAsync(Path.Combine(_carpeta, $"{usuarioId}{extension}"), datos);
    }

    public void Borrar(int usuarioId)
    {
        foreach (var e in Extensiones)
        {
            var ruta = Path.Combine(_carpeta, $"{usuarioId}{e}");
            if (File.Exists(ruta)) File.Delete(ruta);
        }
    }

    public static string ContentType(string ruta) => Path.GetExtension(ruta).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };
}
