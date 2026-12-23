// <copyright file="SpscRing.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

namespace Sendspin.Windows.Services.Audio.Diagnostics;

/// <summary>
/// A fixed-size queue for exactly one writing thread and one reading thread. Neither side locks
/// or allocates, so the audio thread can write to it.
/// </summary>
/// <typeparam name="T">The record type.</typeparam>
public sealed class SpscRing<T>
    where T : struct
{
    private readonly T[] _items;
    private readonly int _mask;
    private long _head;
    private long _tail;

    /// <summary>
    /// Initializes a new instance of the <see cref="SpscRing{T}"/> class.
    /// </summary>
    /// <param name="capacityPowerOfTwo">The capacity; must be a power of two.</param>
    public SpscRing(int capacityPowerOfTwo)
    {
        if (capacityPowerOfTwo < 2 || (capacityPowerOfTwo & (capacityPowerOfTwo - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityPowerOfTwo), "Capacity must be a power of two.");
        }

        _items = new T[capacityPowerOfTwo];
        _mask = capacityPowerOfTwo - 1;
    }

    /// <summary>
    /// Adds an item. Only the writing thread may call this.
    /// </summary>
    /// <param name="item">The item to add.</param>
    /// <returns>False when the ring is full and the item was discarded.</returns>
    public bool TryWrite(in T item)
    {
        var head = _head;
        if (head - Volatile.Read(ref _tail) >= _items.Length)
        {
            return false;
        }

        _items[(int)(head & _mask)] = item;
        Volatile.Write(ref _head, head + 1);
        return true;
    }

    /// <summary>
    /// Takes the oldest item. Only the reading thread may call this.
    /// </summary>
    /// <param name="item">The item taken.</param>
    /// <returns>False when the ring is empty.</returns>
    public bool TryRead(out T item)
    {
        var tail = _tail;
        if (tail >= Volatile.Read(ref _head))
        {
            item = default;
            return false;
        }

        item = _items[(int)(tail & _mask)];
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }
}
