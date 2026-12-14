using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MyCinemaServer.Data;

// Base PROPIA del servidor (MyCinemaServer.db). Decisión D de
// DISENO_MULTIUSUARIO.md, opción 2: aquí viven las cuentas, las sesiones y el
// progreso de los invitados. La base de MyCinema (BibliotecaDb) no se toca:
// el progreso del dueño se sigue escribiendo en LocalMovie, así que la
// sincronización PC ⇄ celular funciona igual que antes.
//
// Esta base la crea y la posee el servidor: puede cambiar de esquema sin
// subir el contrato SCHEMA_DB.md, que es solo para la base de la app WPF.
public class ServidorDb
{
    public const string RolAdmin = "admin";
    public const string RolInvitado = "invitado";

    public string DbPath { get; }

    public ServidorDb(IConfiguration config)
    {
        var ruta = config["MyCinema:ServidorDbPath"] ?? "%LOCALAPPDATA%/MyCinemaServer/MyCinemaServer.db";
        DbPath = Environment.ExpandEnvironmentVariables(ruta.Replace('/', Path.DirectorySeparatorChar));
    }

    private async Task<SqliteConnection> AbrirAsync()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await EjecutarAsync(conn, "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON");
        return conn;
    }

    private static async Task EjecutarAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // Crea la base y las tablas si no existen. Idempotente: se llama en cada
    // arranque. Fechas en ticks de .NET, igual que la base de MyCinema, para
    // que no convivan dos convenciones en el mismo ecosistema.
    public async Task InicializarAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        await using var conn = await AbrirAsync();
        await EjecutarAsync(conn, "PRAGMA journal_mode=WAL");
        await EjecutarAsync(conn, """
            CREATE TABLE IF NOT EXISTS Usuario (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                Username      TEXT NOT NULL UNIQUE COLLATE NOCASE,
                -- NULL en las cuentas del dueño: su contraseña se verifica SIEMPRE
                -- contra UserProfile de MyCinema, así cambiarla en la app WPF
                -- basta y no hay dos copias que se desincronicen.
                PasswordHash  TEXT,
                PasswordSalt  TEXT,
                Rol           TEXT NOT NULL CHECK (Rol IN ('admin','invitado')),
                PerfilId      INTEGER UNIQUE,   -- UserProfile.Id de MyCinema (solo admin)
                CreadoEn      INTEGER NOT NULL
            );

            -- Se guarda el SHA-256 del token, no el token: si alguien copia
            -- este archivo no puede reutilizar las sesiones abiertas.
            CREATE TABLE IF NOT EXISTS Sesion (
                TokenHash     TEXT PRIMARY KEY,
                UsuarioId     INTEGER NOT NULL REFERENCES Usuario(Id) ON DELETE CASCADE,
                CreadaEn      INTEGER NOT NULL,
                ExpiraEn      INTEGER NOT NULL
            );

            -- Progreso de los INVITADOS. El del dueño sigue en LocalMovie.
            CREATE TABLE IF NOT EXISTS Progreso (
                UsuarioId     INTEGER NOT NULL REFERENCES Usuario(Id) ON DELETE CASCADE,
                TmdbId        INTEGER NOT NULL,
                Segundos      REAL    NOT NULL DEFAULT 0,
                Vista         INTEGER NOT NULL DEFAULT 0,
                ActualizadoEn INTEGER NOT NULL,
                PRIMARY KEY (UsuarioId, TmdbId)
            );

            -- Reseñas de los INVITADOS (las del dueño van a LocalMovie, igual
            -- que en el modo Letterboxd de la app WPF). Nota 0.5–5 o NULL.
            CREATE TABLE IF NOT EXISTS Resena (
                UsuarioId     INTEGER NOT NULL REFERENCES Usuario(Id) ON DELETE CASCADE,
                TmdbId        INTEGER NOT NULL,
                Nota          REAL CHECK (Nota IS NULL OR (Nota >= 0.5 AND Nota <= 5)),
                Texto         TEXT,
                ActualizadaEn INTEGER NOT NULL,
                PRIMARY KEY (UsuarioId, TmdbId)
            );

            -- Pedidos: "quiero ver esta película". Título y póster se copian de
            -- TMDB al pedir para que la lista del admin no dependa de TMDB.
            CREATE TABLE IF NOT EXISTS Pedido (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                UsuarioId     INTEGER NOT NULL REFERENCES Usuario(Id) ON DELETE CASCADE,
                TmdbId        INTEGER NOT NULL,
                Titulo        TEXT NOT NULL,
                Anio          TEXT,
                PosterUrl     TEXT,
                Nota          TEXT,
                Estado        TEXT NOT NULL DEFAULT 'pendiente'
                              CHECK (Estado IN ('pendiente','agregada','rechazada')),
                CreadoEn      INTEGER NOT NULL,
                ResueltoEn    INTEGER,
                UNIQUE (UsuarioId, TmdbId)
            );
            """);
    }

    // ── Usuarios ─────────────────────────────────────────────────────────

    public record UsuarioGuardado(int Id, string Username, string Rol, string? Hash, string? Salt);

    public async Task<UsuarioGuardado?> BuscarUsuarioAsync(string username)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, Rol, PasswordHash, PasswordSalt FROM Usuario WHERE Username = @u";
        cmd.Parameters.AddWithValue("@u", username);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync()
            ? new UsuarioGuardado(r.GetInt32(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4))
            : null;
    }

    // Devuelve null si el nombre ya está tomado (UNIQUE COLLATE NOCASE).
    public async Task<Usuario?> CrearInvitadoAsync(string username, string contrasena)
    {
        var (hash, salt) = Auth.Contrasenas.Hashear(contrasena);
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Usuario (Username, PasswordHash, PasswordSalt, Rol, CreadoEn)
            VALUES (@u, @h, @s, 'invitado', @t)
            RETURNING Id
            """;
        cmd.Parameters.AddWithValue("@u", username);
        cmd.Parameters.AddWithValue("@h", hash);
        cmd.Parameters.AddWithValue("@s", salt);
        cmd.Parameters.AddWithValue("@t", DateTime.Now.Ticks);
        try
        {
            var id = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return new Usuario(id, username, RolInvitado);
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) // CONSTRAINT
        {
            return null;
        }
    }

    // La cuenta del dueño se crea la primera vez que entra con su perfil de
    // MyCinema y se reutiliza después. Solo guarda el vínculo, no la contraseña.
    public async Task<Usuario> AsegurarAdminAsync(int perfilId, string username)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Usuario (Username, Rol, PerfilId, CreadoEn)
            VALUES (@u, 'admin', @p, @t)
            ON CONFLICT(PerfilId) DO UPDATE SET Username = excluded.Username
            RETURNING Id
            """;
        cmd.Parameters.AddWithValue("@u", username);
        cmd.Parameters.AddWithValue("@p", perfilId);
        cmd.Parameters.AddWithValue("@t", DateTime.Now.Ticks);
        var id = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        return new Usuario(id, username, RolAdmin);
    }

    // ── Sesiones ─────────────────────────────────────────────────────────

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // Token de 32 bytes de un generador criptográfico. Se devuelve en claro
    // una sola vez (va a la cookie); en la base queda solo su hash.
    public async Task<string> CrearSesionAsync(int usuarioId, TimeSpan duracion)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO Sesion (TokenHash, UsuarioId, CreadaEn, ExpiraEn) VALUES (@h, @u, @c, @e)";
        cmd.Parameters.AddWithValue("@h", HashToken(token));
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@c", DateTime.Now.Ticks);
        cmd.Parameters.AddWithValue("@e", DateTime.Now.Add(duracion).Ticks);
        await cmd.ExecuteNonQueryAsync();
        return token;
    }

    public async Task<Usuario?> UsuarioDeSesionAsync(string token)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT u.Id, u.Username, u.Rol FROM Sesion s
            JOIN Usuario u ON u.Id = s.UsuarioId
            WHERE s.TokenHash = @h AND s.ExpiraEn > @ahora
            """;
        cmd.Parameters.AddWithValue("@h", HashToken(token));
        cmd.Parameters.AddWithValue("@ahora", DateTime.Now.Ticks);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new Usuario(r.GetInt32(0), r.GetString(1), r.GetString(2)) : null;
    }

    // Para el token de video (Auth/TokenMedia): el id ya viene firmado.
    public async Task<Usuario?> UsuarioPorIdAsync(int id)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, Rol FROM Usuario WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new Usuario(r.GetInt32(0), r.GetString(1), r.GetString(2)) : null;
    }

    // Revocable al instante: es la ventaja de guardar la sesión en el servidor
    // frente a un JWT autocontenido, que vive hasta que expira.
    public async Task CerrarSesionAsync(string token)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Sesion WHERE TokenHash = @h OR ExpiraEn <= @ahora";
        cmd.Parameters.AddWithValue("@h", HashToken(token));
        cmd.Parameters.AddWithValue("@ahora", DateTime.Now.Ticks);
        await cmd.ExecuteNonQueryAsync();
    }

    // ── Progreso de invitados ────────────────────────────────────────────

    public record ProgresoInvitado(int TmdbId, double Segundos, bool Vista, long ActualizadoEn);

    public async Task<Dictionary<int, ProgresoInvitado>> GetProgresoAsync(int usuarioId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TmdbId, Segundos, Vista, ActualizadoEn FROM Progreso WHERE UsuarioId = @u";
        cmd.Parameters.AddWithValue("@u", usuarioId);
        var mapa = new Dictionary<int, ProgresoInvitado>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            mapa[r.GetInt32(0)] = new ProgresoInvitado(r.GetInt32(0), r.GetDouble(1), r.GetInt64(2) != 0, r.GetInt64(3));
        return mapa;
    }

    // Mismas reglas que GuardarProgresoAsync de BibliotecaDb: al terminar,
    // vista = 1 y segundos = 0 (sale de "continuar viendo" pero queda vista).
    public async Task GuardarProgresoAsync(int usuarioId, int tmdbId, double segundos, bool vista)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = vista
            ? """
              INSERT INTO Progreso (UsuarioId, TmdbId, Segundos, Vista, ActualizadoEn)
              VALUES (@u, @id, 0, 1, @t)
              ON CONFLICT(UsuarioId, TmdbId) DO UPDATE SET Segundos = 0, Vista = 1, ActualizadoEn = @t
              """
            : """
              INSERT INTO Progreso (UsuarioId, TmdbId, Segundos, Vista, ActualizadoEn)
              VALUES (@u, @id, @s, 0, @t)
              ON CONFLICT(UsuarioId, TmdbId) DO UPDATE SET Segundos = @s, ActualizadoEn = @t
              """;
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@t", DateTime.Now.Ticks);
        if (!vista) cmd.Parameters.AddWithValue("@s", Math.Max(0, segundos));
        await cmd.ExecuteNonQueryAsync();
    }

    // ── Reseñas de invitados ─────────────────────────────────────────────

    public record ResenaGuardada(int UsuarioId, string Username, int TmdbId, double? Nota, string? Texto, long ActualizadaEn);

    public async Task<List<ResenaGuardada>> GetResenasAsync(int tmdbId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.UsuarioId, u.Username, r.TmdbId, r.Nota, r.Texto, r.ActualizadaEn
            FROM Resena r JOIN Usuario u ON u.Id = r.UsuarioId
            WHERE r.TmdbId = @id ORDER BY r.ActualizadaEn DESC
            """;
        cmd.Parameters.AddWithValue("@id", tmdbId);
        var lista = new List<ResenaGuardada>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            lista.Add(new ResenaGuardada(r.GetInt32(0), r.GetString(1), r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5)));
        return lista;
    }

    public async Task GuardarResenaAsync(int usuarioId, int tmdbId, double? nota, string? texto)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Resena (UsuarioId, TmdbId, Nota, Texto, ActualizadaEn) VALUES (@u, @id, @n, @t, @a)
            ON CONFLICT(UsuarioId, TmdbId) DO UPDATE SET Nota = @n, Texto = @t, ActualizadaEn = @a
            """;
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@n", (object?)nota ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@t", (object?)texto ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", DateTime.Now.Ticks);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task BorrarResenaAsync(int usuarioId, int tmdbId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Resena WHERE UsuarioId = @u AND TmdbId = @id";
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        await cmd.ExecuteNonQueryAsync();
    }

    // Nombre con que se firman las reseñas del dueño (las de LocalMovie no
    // guardan autor: la app WPF tiene una sola nota por película). Se usa la
    // primera cuenta admin, que es el perfil con que el dueño entró a la web.
    public async Task<(int Id, string Username)?> DuenoAsync()
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username FROM Usuario WHERE Rol = 'admin' ORDER BY Id LIMIT 1";
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetInt32(0), r.GetString(1)) : null;
    }

    // ── Pedidos ──────────────────────────────────────────────────────────

    public record PedidoGuardado(int Id, int UsuarioId, string Username, int TmdbId, string Titulo,
        string? Anio, string? PosterUrl, string? Nota, string Estado, long CreadoEn, long? ResueltoEn);

    private const string ColumnasPedido = """
        p.Id, p.UsuarioId, u.Username, p.TmdbId, p.Titulo, p.Anio, p.PosterUrl, p.Nota,
        p.Estado, p.CreadoEn, p.ResueltoEn
        """;

    private static PedidoGuardado LeerPedido(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8), r.GetInt64(9),
        r.IsDBNull(10) ? null : r.GetInt64(10));

    // Pedir de nuevo una película rechazada la vuelve a dejar pendiente.
    public async Task CrearPedidoAsync(int usuarioId, int tmdbId, string titulo, string? anio, string? poster, string? nota)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Pedido (UsuarioId, TmdbId, Titulo, Anio, PosterUrl, Nota, CreadoEn)
            VALUES (@u, @id, @t, @a, @p, @n, @c)
            ON CONFLICT(UsuarioId, TmdbId) DO UPDATE SET
                Estado = 'pendiente', Nota = @n, CreadoEn = @c, ResueltoEn = NULL
            """;
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@t", titulo);
        cmd.Parameters.AddWithValue("@a", (object?)anio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@p", (object?)poster ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@n", (object?)nota ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@c", DateTime.Now.Ticks);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<PedidoGuardado?> GetMiPedidoAsync(int usuarioId, int tmdbId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ColumnasPedido} FROM Pedido p JOIN Usuario u ON u.Id = p.UsuarioId " +
                          "WHERE p.UsuarioId = @u AND p.TmdbId = @id";
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? LeerPedido(r) : null;
    }

    public async Task<List<PedidoGuardado>> GetPedidosAsync(int? usuarioId = null)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        // Pendientes primero; de los resueltos, solo los de los últimos 30 días.
        cmd.CommandText = $"SELECT {ColumnasPedido} FROM Pedido p JOIN Usuario u ON u.Id = p.UsuarioId " +
                          "WHERE (p.Estado = 'pendiente' OR p.ResueltoEn > @desde) " +
                          (usuarioId is null ? "" : "AND p.UsuarioId = @u ") +
                          "ORDER BY p.Estado != 'pendiente', p.CreadoEn DESC";
        cmd.Parameters.AddWithValue("@desde", DateTime.Now.AddDays(-30).Ticks);
        if (usuarioId is not null) cmd.Parameters.AddWithValue("@u", usuarioId);
        var lista = new List<PedidoGuardado>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) lista.Add(LeerPedido(r));
        return lista;
    }

    public async Task<bool> CancelarPedidoAsync(int usuarioId, int tmdbId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Pedido WHERE UsuarioId = @u AND TmdbId = @id AND Estado = 'pendiente'";
        cmd.Parameters.AddWithValue("@u", usuarioId);
        cmd.Parameters.AddWithValue("@id", tmdbId);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<bool> RechazarPedidoAsync(int pedidoId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Pedido SET Estado = 'rechazada', ResueltoEn = @a WHERE Id = @id AND Estado = 'pendiente'";
        cmd.Parameters.AddWithValue("@id", pedidoId);
        cmd.Parameters.AddWithValue("@a", DateTime.Now.Ticks);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    // Al vincular un archivo, todos los pedidos de esa película se cumplen
    // solos: el admin no tiene que acordarse de marcarlos.
    public async Task<int> CumplirPedidosAsync(int tmdbId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Pedido SET Estado = 'agregada', ResueltoEn = @a WHERE TmdbId = @id AND Estado = 'pendiente'";
        cmd.Parameters.AddWithValue("@id", tmdbId);
        cmd.Parameters.AddWithValue("@a", DateTime.Now.Ticks);
        return await cmd.ExecuteNonQueryAsync();
    }

    // UserProfile.Id de MyCinema de una cuenta admin (null si es invitado).
    public async Task<int?> PerfilIdDeAsync(int usuarioId)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PerfilId FROM Usuario WHERE Id = @u";
        cmd.Parameters.AddWithValue("@u", usuarioId);
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? null : Convert.ToInt32(v);
    }
}
