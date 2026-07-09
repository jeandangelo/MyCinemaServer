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
