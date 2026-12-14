namespace MyCinemaServer.Data;

// Modelos slim de LECTURA del contrato SCHEMA_DB.md. Espejan solo las
// columnas que el servidor consume; cualquier cambio sube la versión del
// contrato (patrón del ecosistema: integración por datos, no por código).

public record Pelicula(
    int TmdbId,
    string Title,
    string? ImageUrl,
    string? Overview,
    string? Year,
    string? Rating,
    double? UserRating,
    bool IsWatched,
    bool IsWatchlist,
    double ProgressSeconds,
    bool TieneArchivo,
    // Pistas para el cliente: cómo se sirve este video.
    string? Contenedor,
    bool RequiereRemux);

public record Perfil(int Id, string? Username, string? AvatarPath);

// Cuerpo de POST /api/progress. Watched=true marca vista y resetea progreso
// (mismo comportamiento que el cierre del player WPF al superar el 90%).
public record ProgresoDto(int TmdbId, double Seconds, bool? Watched);

// Quién hizo la petición. Rol "admin" = perfil de MyCinema (el dueño: su
// progreso vive en LocalMovie); "invitado" = cuenta creada desde la web (su
// progreso vive en la base propia del servidor).
public record Usuario(int Id, string Username, string Rol)
{
    public bool EsAdmin => Rol == ServidorDb.RolAdmin;
}

// Cuerpo de POST /api/auth/login y /api/auth/register.
public record CredencialesDto(string? Username, string? Password);

// Cuerpo de POST /api/admin/link: ruta RELATIVA a PeliculasRoot + película TMDB.
public record VincularDto(string? Path, int TmdbId);

// PUT /api/reviews/{tmdbId}: nota 0.5–5 en pasos de 0.5 (o null) y texto libre.
public record ResenaDto(double? Rating, string? Text);

// POST /api/requests: la película pedida y un comentario opcional.
public record PedidoDto(int TmdbId, string? Note);

// POST /api/admin/scenes: un corte de escena, en segundos reales dentro de la
// película (el cliente ya suma el offset del stream HLS).
public record EscenaDto(int TmdbId, double In, double Out);
