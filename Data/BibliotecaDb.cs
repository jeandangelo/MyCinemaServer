using Microsoft.Data.Sqlite;
using MyCinemaServer.Streaming;

namespace MyCinemaServer.Data;

// Único punto de acceso al SQLite de MyCinema, según SCHEMA_DB.md.
// Reglas duras:
//  - Solo se leen las columnas del contrato (SELECT explícitos, nunca *).
//  - El servidor escribe ProgressSeconds/IsWatched/LastPlayedAt (cualquier
//    usuario admin) y, desde el contrato v4, vincula archivos (VincularAsync /
//    DesvincularAsync, solo admin). Nada más.
//  - PasswordHash/PasswordSalt solo se leen en VerificarPerfilAsync (contrato v3).
//  - Concurrencia con la app WPF: WAL al arrancar, busy_timeout=5000 en cada
//    conexión y reintentos ante SQLITE_BUSY/LOCKED.
public class BibliotecaDb
{
    private readonly string _dbPath;

    public string DbPath => _dbPath;

    public BibliotecaDb(IConfiguration config)
    {
        var ruta = config["MyCinema:DbPath"]
            ?? throw new InvalidOperationException("Falta MyCinema:DbPath en appsettings.json");
        _dbPath = Environment.ExpandEnvironmentVariables(ruta.Replace('/', Path.DirectorySeparatorChar));
    }

    private async Task<SqliteConnection> AbrirAsync()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await EjecutarAsync(conn, "PRAGMA busy_timeout=5000");
        return conn;
    }

    // WAL persiste en el archivo de la DB: beneficia también a la app WPF
    // sin tocarla (lectores y escritor dejan de bloquearse entre sí).
    public async Task ActivarWalAsync()
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL";
        var modo = (string?)await cmd.ExecuteScalarAsync();
        if (!string.Equals(modo, "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"No se pudo activar WAL (journal_mode={modo})");
    }

    // Añade LastPlayedAt si falta (contrato v2). Es la ÚNICA modificación de
    // esquema que hace el servidor, y es aditiva: sqlite-net (la app WPF) ignora
    // las columnas que no estén en su modelo, así que MyCinema sigue funcionando
    // aunque todavía no conozca esta.
    //
    // Hacía falta porque "continuar viendo" tiene que ordenarse por lo último
    // reproducido y no había ningún dato con esa información: WatchedAt es el
    // diario de películas terminadas y AddedAt es cuándo se agregó a la
    // biblioteca. Ninguno responde "¿cuál toqué hace un rato?".
    // Se intenta el ALTER y se captura el error de columna duplicada, en vez de
    // consultar antes si existe. Consultar y luego actuar es dos operaciones
    // donde debería haber una: además de la condición de carrera, la detección
    // por pragma_table_info daba un resultado distinto al de una lectura
    // externa sobre el mismo archivo. Intentar la operación y tratar su fallo
    // esperado como éxito no depende de que la introspección sea fiable.
    public async Task<string> AsegurarEsquemaAsync()
    {
        await using var conn = await AbrirAsync();
        try
        {
            await EjecutarAsync(conn, "ALTER TABLE LocalMovie ADD COLUMN LastPlayedAt INTEGER");
            return "LastPlayedAt añadida (contrato v2)";
        }
        catch (SqliteException e) when (e.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            return "LastPlayedAt ya existía";
        }
    }

    private static async Task EjecutarAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // Reintentos con espera creciente para SQLITE_BUSY (5) / SQLITE_LOCKED (6):
    // la app WPF puede estar escribiendo progreso en el mismo instante.
    private static async Task<T> ReintentarAsync<T>(Func<Task<T>> operacion, int intentos = 3)
    {
        for (int i = 1; ; i++)
        {
            try { return await operacion(); }
            catch (SqliteException e) when ((e.SqliteErrorCode == 5 || e.SqliteErrorCode == 6) && i < intentos)
            {
                await Task.Delay(300 * i);
            }
        }
    }

    // Columnas de LocalMovie que consume el servidor (contrato v1).
    private const string ColumnasPelicula =
        "TmdbId, Title, ImageUrl, Overview, Year, Rating, UserRating, " +
        "IsWatched, IsWatchlist, ProgressSeconds, FilePath";

    private static Pelicula LeerPelicula(SqliteDataReader r)
    {
        var filePath = r.IsDBNull(10) ? null : r.GetString(10);
        return new Pelicula(
            TmdbId: r.GetInt32(0),
            Title: r.GetString(1),
            ImageUrl: r.IsDBNull(2) ? null : r.GetString(2),
            Overview: r.IsDBNull(3) ? null : r.GetString(3),
            Year: r.IsDBNull(4) ? null : r.GetString(4),
            Rating: r.IsDBNull(5) ? null : r.GetString(5),
            UserRating: r.IsDBNull(6) ? null : r.GetDouble(6),
            IsWatched: !r.IsDBNull(7) && r.GetInt64(7) != 0,
            IsWatchlist: !r.IsDBNull(8) && r.GetInt64(8) != 0,
            ProgressSeconds: r.IsDBNull(9) ? 0 : r.GetDouble(9),
            TieneArchivo: !string.IsNullOrEmpty(filePath),
            Contenedor: string.IsNullOrEmpty(filePath)
                ? null : Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant(),
            RequiereRemux: !string.IsNullOrEmpty(filePath) && Video.RequiereProcesamiento(filePath));
    }

    // Biblioteca: todo lo que tiene metadata real (los stubs sin título que
    // deja la app al vincular se excluyen, igual que hace el Home WPF).
    public Task<List<Pelicula>> GetPeliculasAsync() => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ColumnasPelicula} FROM LocalMovie " +
                          "WHERE Title IS NOT NULL AND Title != '' ORDER BY Title";
        var lista = new List<Pelicula>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) lista.Add(LeerPelicula((SqliteDataReader)r));
        return lista;
    });

    public Task<Pelicula?> GetPeliculaAsync(int tmdbId) => ReintentarAsync<Pelicula?>(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ColumnasPelicula} FROM LocalMovie " +
                          "WHERE TmdbId = @id AND Title IS NOT NULL AND Title != '' LIMIT 1";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? LeerPelicula((SqliteDataReader)r) : null;
    });

    // Mismo criterio que GetContinueWatchingAsync de la app WPF.
    public Task<List<Pelicula>> GetContinuarViendoAsync() => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        // "Continuar viendo" = hay progreso pendiente, punto. NO se filtra por
        // IsWatched: una película ya vista que se está reviendo tiene que volver
        // a aparecer aquí, conservando su marca de vista.
        //
        // El modelo funciona porque las dos columnas responden preguntas
        // distintas: IsWatched es historial ("¿la viste alguna vez?") y
        // ProgressSeconds es estado actual ("¿te quedó a medias?"). Al terminar
        // una película se pone ProgressSeconds = 0 e IsWatched = 1, así que sale
        // sola de esta lista; al reabrirla el progreso vuelve a subir y reaparece.
        // Orden: lo último reproducido primero. Las que nunca se tocaron desde
        // que existe LastPlayedAt quedan al final (COALESCE a 0), y se irán
        // ordenando solas a medida que se reproduzcan.
        cmd.CommandText = $"SELECT {ColumnasPelicula} FROM LocalMovie " +
                          "WHERE ProgressSeconds > 5 " +
                          "AND FilePath IS NOT NULL AND Title IS NOT NULL AND Title != '' " +
                          "ORDER BY COALESCE(LastPlayedAt, 0) DESC";
        var lista = new List<Pelicula>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) lista.Add(LeerPelicula((SqliteDataReader)r));
        return lista;
    });

    public Task<string?> GetRutaArchivoAsync(int tmdbId) => ReintentarAsync<string?>(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FilePath FROM LocalMovie WHERE TmdbId = @id " +
                          "AND FilePath IS NOT NULL AND FilePath != '' LIMIT 1";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        return (string?)await cmd.ExecuteScalarAsync();
    });

    // Contrato v3: PasswordHash/PasswordSalt se LEEN para verificar el login del
    // dueño, pero nunca salen de este método ni viajan por la API. La
    // comparación se hace aquí mismo y solo se devuelve el perfil si coincide.
    // Búsqueda sin distinguir mayúsculas, igual que el login de la app WPF
    // no obliga a recordar si el perfil se escribió "Jean" o "jean".
    public Task<Perfil?> VerificarPerfilAsync(string username, string contrasena)
        => ReintentarAsync<Perfil?>(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, AvatarPath, PasswordHash, PasswordSalt FROM UserProfile " +
                          "WHERE Username = @u COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("@u", username);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;

        var hash = r.IsDBNull(3) ? null : r.GetString(3);
        var salt = r.IsDBNull(4) ? null : r.GetString(4);
        if (!Auth.Contrasenas.Verificar(contrasena, hash, salt)) return null;

        return new Perfil(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
    });

    // Para el registro: un invitado no puede tomar el nombre de un perfil de
    // MyCinema, o el login no sabría a cuál de los dos se refiere.
    public Task<bool> ExistePerfilAsync(string username) => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM UserProfile WHERE Username = @u COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("@u", username);
        return await cmd.ExecuteScalarAsync() is not null;
    });

    // Solo Id/Username/AvatarPath: los hashes no salen de VerificarPerfilAsync.
    public Task<List<Perfil>> GetPerfilesAsync() => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, AvatarPath FROM UserProfile ORDER BY Id";
        var lista = new List<Perfil>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            lista.Add(new Perfil(
                r.GetInt32(0),
                r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2)));
        return lista;
    });

    // FRONTERA DE ESCRITURA del contrato: solo ProgressSeconds/IsWatched.
    // Watched=true replica el cierre del player WPF: vista + progreso a 0
    // (así la película sale de "Continuar viendo" en ambos mundos).
    public Task<bool> GuardarProgresoAsync(int tmdbId, double seconds, bool watched)
        => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        // LastPlayedAt se toca SIEMPRE, también al terminar: aunque la película
        // salga de "continuar viendo", la marca sirve para ordenarla si se
        // vuelve a empezar. Ticks de .NET, igual que el resto de fechas
        // (convención de sqlite-net, ver SCHEMA_DB.md).
        cmd.CommandText = watched
            ? "UPDATE LocalMovie SET ProgressSeconds = 0, IsWatched = 1, LastPlayedAt = @ahora WHERE TmdbId = @id"
            : "UPDATE LocalMovie SET ProgressSeconds = @s, LastPlayedAt = @ahora WHERE TmdbId = @id";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@ahora", DateTime.Now.Ticks);
        if (!watched) cmd.Parameters.AddWithValue("@s", Math.Max(0, seconds));
        return await cmd.ExecuteNonQueryAsync() > 0;
    });

    // ── Vincular archivos (contrato v4, solo admin) ───────────────────────

    // Ruta de archivo → película que la usa. Sin distinguir mayúsculas:
    // Windows no las distingue y la app WPF guarda la ruta tal como la eligió
    // el diálogo de archivos.
    public Task<Dictionary<string, (int TmdbId, string? Title)>> GetVinculosAsync() => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FilePath, TmdbId, Title FROM LocalMovie WHERE FilePath IS NOT NULL AND FilePath != ''";
        var mapa = new Dictionary<string, (int, string?)>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            mapa[Path.GetFullPath(r.GetString(0))] = (r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2));
        return mapa;
    });

    public record MetadataPelicula(string Title, string? ImageUrl, string? Overview, string? Year, string? Rating);

    // Equivale a UpdateMovieLinkAsync + SaveMovieMetadataAsync de la app WPF,
    // en UNA transacción: o queda la película completa, o no queda nada (nunca
    // un stub sin título, que la biblioteca filtra y "desaparece").
    // Si la película ya existía (vista, en la lista, con nota) se respetan
    // esos datos: solo se actualizan archivo y metadata, igual que la app.
    public Task<bool> VincularAsync(int tmdbId, string filePath, MetadataPelicula meta) => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        await using var buscar = conn.CreateCommand();
        buscar.Transaction = tx;
        buscar.CommandText = "SELECT Id FROM LocalMovie WHERE TmdbId = @id LIMIT 1";
        buscar.Parameters.AddWithValue("@id", tmdbId);
        var existente = await buscar.ExecuteScalarAsync();

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = existente is null
            ? """
              INSERT INTO LocalMovie (TmdbId, Title, ImageUrl, Overview, Year, Rating, FilePath,
                                      IsWatchlist, IsWatched, IsFavorite, IsDownloaded, ProgressSeconds, AddedAt)
              VALUES (@id, @t, @img, @ov, @y, @r, @fp, 0, 0, 0, 0, 0, @ahora)
              """
            : """
              UPDATE LocalMovie SET Title = @t, ImageUrl = @img, Overview = @ov, Year = @y,
                                    Rating = @r, FilePath = @fp
              WHERE TmdbId = @id
              """;
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@t", meta.Title);
        cmd.Parameters.AddWithValue("@img", (object?)meta.ImageUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ov", (object?)meta.Overview ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@y", (object?)meta.Year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@r", (object?)meta.Rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fp", filePath);
        cmd.Parameters.AddWithValue("@ahora", DateTime.Now.Ticks);
        var filas = await cmd.ExecuteNonQueryAsync();

        await tx.CommitAsync();
        return filas > 0;
    });

    // Igual que "quitar archivo" en la app WPF: FilePath vacío. La película
    // sigue existiendo con su historial; solo deja de ser reproducible.
    public Task<bool> DesvincularAsync(int tmdbId) => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE LocalMovie SET FilePath = '' WHERE TmdbId = @id";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        return await cmd.ExecuteNonQueryAsync() > 0;
    });

    // ── Reseña del dueño (contrato v5) ───────────────────────────────────
    // Es el modo Letterboxd de la app WPF: UserRating + ReviewText en
    // LocalMovie, así lo que escribas en la web aparece en la app y viceversa.

    public Task<(double? Nota, string? Texto)?> GetResenaDuenoAsync(int tmdbId) =>
        ReintentarAsync<(double?, string?)?>(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT UserRating, ReviewText FROM LocalMovie WHERE TmdbId = @id " +
                          "AND (UserRating IS NOT NULL OR (ReviewText IS NOT NULL AND ReviewText != '')) LIMIT 1";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return (r.IsDBNull(0) ? null : r.GetDouble(0), r.IsDBNull(1) ? null : r.GetString(1));
    });

    // Si la película no existe en LocalMovie se crea SIN archivo (como hace
    // SetRatingAsync de la app WPF), pero con su metadata de TMDB para que no
    // quede un stub sin título. No toca FilePath, progreso ni marcas.
    public Task GuardarResenaDuenoAsync(int tmdbId, double? nota, string? texto, MetadataPelicula meta) =>
        ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE LocalMovie SET UserRating = @n, ReviewText = @t WHERE TmdbId = @id;
            INSERT INTO LocalMovie (TmdbId, Title, ImageUrl, Overview, Year, Rating, UserRating, ReviewText,
                                    IsWatchlist, IsWatched, IsFavorite, IsDownloaded, ProgressSeconds, AddedAt)
            SELECT @id, @title, @img, @ov, @y, @r, @n, @t, 0, 0, 0, 0, 0, @ahora
            WHERE changes() = 0;
            """;
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@n", (object?)nota ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@t", (object?)texto ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@title", meta.Title);
        cmd.Parameters.AddWithValue("@img", (object?)meta.ImageUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ov", (object?)meta.Overview ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@y", (object?)meta.Year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@r", (object?)meta.Rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ahora", DateTime.Now.Ticks);
        await cmd.ExecuteNonQueryAsync();
        return true;
    });

    public Task BorrarResenaDuenoAsync(int tmdbId) => ReintentarAsync(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE LocalMovie SET UserRating = NULL, ReviewText = NULL WHERE TmdbId = @id";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        await cmd.ExecuteNonQueryAsync();
        return true;
    });

    // Foto elegida en la app de escritorio (ruta local; puede ser NULL).
    public Task<string?> GetAvatarPerfilAsync(int perfilId) => ReintentarAsync<string?>(async () =>
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AvatarPath FROM UserProfile WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", perfilId);
        return await cmd.ExecuteScalarAsync() as string;
    });
}
