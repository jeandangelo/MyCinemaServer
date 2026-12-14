using System.Collections.Concurrent;

namespace MyCinemaServer.Streaming;

// Quién está viendo qué, en memoria. Regla de Jean (14-dic-2026): una película
// la ve una sola persona a la vez. Si otro usuario intenta abrirla, se le
// bloquea y se le dice quién la está viendo. Así se evita además que dos
// conversiones HLS de la misma película se pisen (la sesión HLS es por
// película, no por usuario).
//
// El cliente manda un "latido" cada 15 s mientras el reproductor está abierto.
// Si el latido deja de llegar (cerró la pestaña, se cortó la red, se apagó el
// celular) la película se libera sola tras Vencimiento, sin que nadie tenga
// que "soltarla" a mano. En memoria a propósito: si el servidor se reinicia,
// nadie está viendo nada.
public sealed class Reproducciones
{
    private static readonly TimeSpan Vencimiento = TimeSpan.FromSeconds(45);

    public record Ocupante(int UsuarioId, string Username, DateTime UltimoLatido);

    private readonly ConcurrentDictionary<int, Ocupante> _activas = new();
    private readonly object _candado = new();

    // Devuelve null si el usuario puede ver la película (y la deja tomada a
    // su nombre); si no, quién la tiene. El mismo usuario en dos aparatos sí
    // puede: el bloqueo es entre personas, no entre pantallas.
    public Ocupante? Tomar(int tmdbId, int usuarioId, string username)
    {
        lock (_candado) // leer-y-escribir debe ser atómico: dos "start" a la vez
        {
            if (_activas.TryGetValue(tmdbId, out var actual)
                && actual.UsuarioId != usuarioId
                && DateTime.UtcNow - actual.UltimoLatido < Vencimiento)
                return actual;

            _activas[tmdbId] = new Ocupante(usuarioId, username, DateTime.UtcNow);
            return null;
        }
    }

    // Para el streaming: ¿la tiene otra persona? No toma nada.
    public Ocupante? OcupadaPorOtro(int tmdbId, int usuarioId) =>
        _activas.TryGetValue(tmdbId, out var o)
        && o.UsuarioId != usuarioId
        && DateTime.UtcNow - o.UltimoLatido < Vencimiento
            ? o : null;

    // Solo quien la tiene puede soltarla. Devuelve true si quedó libre.
    public bool Soltar(int tmdbId, int usuarioId)
    {
        lock (_candado)
        {
            if (_activas.TryGetValue(tmdbId, out var o) && o.UsuarioId == usuarioId)
                return _activas.TryRemove(tmdbId, out _);
            return false;
        }
    }
}
