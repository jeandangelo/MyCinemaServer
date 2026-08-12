using Microsoft.Data.Sqlite;
using MyCinemaServer.Streaming;

namespace MyCinemaServer.Data;

// Único punto de acceso al SQLite de MyCinema, según SCHEMA_DB.md.
// Reglas duras:
//  - Solo se leen las columnas del contrato (SELECT explícitos, nunca *).
//  - El servidor escribe ÚNICAMENTE ProgressSeconds/IsWatched.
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
        cmd.CommandText = $"SELECT {ColumnasPelicula} FROM LocalMovie " +
                          "WHERE ProgressSeconds > 5 " +
                          "AND FilePath IS NOT NULL AND Title IS NOT NULL AND Title != ''";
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

    // PasswordHash/PasswordSalt jamás se leen (SCHEMA_DB.md).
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
        cmd.CommandText = watched
            ? "UPDATE LocalMovie SET ProgressSeconds = 0, IsWatched = 1 WHERE TmdbId = @id"
            : "UPDATE LocalMovie SET ProgressSeconds = @s WHERE TmdbId = @id";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        if (!watched) cmd.Parameters.AddWithValue("@s", Math.Max(0, seconds));
        return await cmd.ExecuteNonQueryAsync() > 0;
    });
}
