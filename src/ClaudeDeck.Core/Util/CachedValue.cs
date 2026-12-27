namespace ClaudeDeck.Core.Util;

/// <summary>Valeur coûteuse à calculer (lecture de fichier, liste des processus), gardée un court moment.</summary>
public sealed class CachedValue<T>(Func<T> compute, TimeSpan lifetime)
{
    private readonly object _gate = new();
    private T _value = default!;
    private long _expiresAt;
    private bool _valid;

    public T Value
    {
        get
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (!_valid || now >= _expiresAt)
                {
                    _value = compute();
                    _expiresAt = now + (long)lifetime.TotalMilliseconds;
                    _valid = true;
                }
                return _value;
            }
        }
    }

    public void Invalidate()
    {
        lock (_gate) _valid = false;
    }
}
