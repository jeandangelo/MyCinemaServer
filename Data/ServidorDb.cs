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
}
