using System.Globalization;
using System.Numerics;

namespace CsPython;

/// <summary>The runtime kind of a <see cref="Value"/>: one kind per concrete type.</summary>
public enum Kind : byte
{
    /// <summary><c>None</c>.</summary>
    None,
    /// <summary>A <c>bool</c>.</summary>
    Bool,
    /// <summary>An <c>int</c> of any magnitude.</summary>
    Int,
    /// <summary>A <c>float</c>.</summary>
    Float,
    /// <summary>A <c>complex</c>.</summary>
    Complex,
    /// <summary>A <c>str</c>.</summary>
    Str,
    /// <summary>A <c>bytes</c>.</summary>
    Bytes,
    /// <summary>A <c>list</c> or a list subclass.</summary>
    List,
    /// <summary>A <c>tuple</c> or a tuple subclass, such as a namedtuple.</summary>
    Tuple,
    /// <summary>A <c>dict</c> or a dict subclass, such as an <c>OrderedDict</c>.</summary>
    Dict,
    /// <summary>A <c>set</c>.</summary>
    Set,
    /// <summary>A <c>frozenset</c>.</summary>
    FrozenSet,
    /// <summary>A routine: a function, a builtin function, a bound method or a method descriptor (what <c>inspect.isroutine</c> accepts).</summary>
    Function,
    /// <summary>A class (an instance of <c>type</c>).</summary>
    Class,
    /// <summary>A module.</summary>
    Module,
    /// <summary>Any other object: an instance, an exception, a generator, a <c>bytearray</c>, ...</summary>
    Object,
}

/// <summary>Names of <see cref="Kind"/> values.</summary>
public static class KindExtensions
{
    private static readonly string[] Names =
    [
        "none", "bool", "int", "float", "complex", "str", "bytes",
        "list", "tuple", "dict", "set", "frozenset",
        "function", "class", "module", "object",
    ];

    /// <summary>The kind's Python name in lower case: <c>frozenset</c>, <c>str</c>, <c>none</c>.</summary>
    public static string PythonName(this Kind kind) =>
        (int)kind < Names.Length ? Names[(int)kind] : "kind(" + ((int)kind).ToString(CultureInfo.InvariantCulture) + ")";
}

/// <summary>
/// One argument of a Python call: a <see cref="Value"/> is a positional argument, a
/// <see cref="Kwarg"/> a keyword argument. <c>f(1, sep=",")</c> is written
/// <c>f.Call(1, new Kwarg("sep", ","))</c>.
/// </summary>
public abstract class Arg
{
    private protected Arg() { }

    /// <summary>A <c>bool</c> positional argument.</summary>
    public static implicit operator Arg(bool v) => Value.Of(v);
    /// <summary>An <c>int</c> positional argument.</summary>
    public static implicit operator Arg(int v) => Value.Of((long)v);
    /// <summary>An <c>int</c> positional argument.</summary>
    public static implicit operator Arg(uint v) => Value.Of((long)v);
    /// <summary>An <c>int</c> positional argument.</summary>
    public static implicit operator Arg(long v) => Value.Of(v);
    /// <summary>An <c>int</c> positional argument.</summary>
    public static implicit operator Arg(ulong v) => Value.Of(v);
    /// <summary>An <c>int</c> positional argument.</summary>
    public static implicit operator Arg(BigInteger v) => Value.Of(v);
    /// <summary>A <c>float</c> positional argument.</summary>
    public static implicit operator Arg(double v) => Value.Of(v);
    /// <summary>A <c>complex</c> positional argument.</summary>
    public static implicit operator Arg(Complex v) => Value.Of(v);
    /// <summary>A <c>str</c> positional argument; null is <c>None</c>.</summary>
    public static implicit operator Arg(string? v) => Value.Of(v);
    /// <summary>A <c>bytes</c> positional argument; null is <c>None</c>.</summary>
    public static implicit operator Arg(byte[]? v) => Value.Of(v);
}

/// <summary>The keyword argument <c>name=value</c> of a call.</summary>
public sealed class Kwarg : Arg
{
    /// <summary>Makes the keyword argument; a null value is <c>None</c>.</summary>
    public Kwarg(string name, Value? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        Value = value ?? CsPython.Value.None;
    }

    /// <summary>The parameter's name.</summary>
    public string Name { get; }

    /// <summary>The argument.</summary>
    public Value Value { get; }
}

/// <summary>
/// Any Python value. The concrete types are the only implementations: <see cref="NoneValue"/>,
/// <see cref="BoolValue"/>, <see cref="IntValue"/>, <see cref="FloatValue"/>,
/// <see cref="ComplexValue"/>, <see cref="StrValue"/> and <see cref="BytesValue"/> cross the
/// bridge by value; every other object crosses by an identity-preserving handle and is an
/// <see cref="ObjectValue"/> (<see cref="ListValue"/>, <see cref="TupleValue"/>,
/// <see cref="DictValue"/>, <see cref="SetValue"/>, <see cref="FrozenSetValue"/>,
/// <see cref="FunctionValue"/>, <see cref="ClassValue"/>, <see cref="ModuleValue"/>, or the plain
/// <see cref="ObjectValue"/> for everything else).
/// </summary>
/// <remarks>
/// Only exact instances of the immutable built-ins cross by value: an instance of a subclass of
/// one of them (an <c>IntEnum</c> member, a <c>str</c> subclass) is an object with its own
/// identity and crosses by handle.
/// </remarks>
public abstract class Value : Arg
{
    private protected Value() { }

    /// <summary>The value's kind.</summary>
    public abstract Kind Kind { get; }

    /// <summary><c>None</c>.</summary>
    public static NoneValue None { get; } = new();

    /// <summary>A Python <c>bool</c>.</summary>
    public static BoolValue Of(bool v) => v ? BoolValue.True : BoolValue.False;
    /// <summary>A Python <c>int</c>.</summary>
    public static IntValue Of(long v) => new(v);
    /// <summary>A Python <c>int</c>.</summary>
    public static IntValue Of(ulong v) => v <= long.MaxValue ? new((long)v) : new((BigInteger)v);
    /// <summary>A Python <c>int</c> of any magnitude.</summary>
    public static IntValue Of(BigInteger v) => new(v);
    /// <summary>A Python <c>float</c>.</summary>
    public static FloatValue Of(double v) => new(v);
    /// <summary>A Python <c>complex</c>.</summary>
    public static ComplexValue Of(Complex v) => new(v);
    /// <summary>A Python <c>str</c>; null is <c>None</c>.</summary>
    public static Value Of(string? v) => v is null ? None : new StrValue(v);
    /// <summary>A Python <c>bytes</c> holding a copy of <paramref name="v"/>; null is <c>None</c>.</summary>
    public static Value Of(byte[]? v) => v is null ? None : new BytesValue(v.AsSpan().ToArray());
    /// <summary>A Python <c>bytes</c> holding a copy of <paramref name="v"/>.</summary>
    public static BytesValue Of(ReadOnlySpan<byte> v) => new(v.ToArray());

    /// <summary>
    /// This value as the concrete type <typeparamref name="T"/>, for call sites that know the
    /// type they expect. <typeparamref name="T"/> may be <see cref="ObjectValue"/>, which accepts
    /// every handle-backed value.
    /// </summary>
    /// <exception cref="InvalidCastException">The value is of another kind.</exception>
    public T As<T>() where T : Value =>
        this as T ?? throw new InvalidCastException($"python: value is {Kind.PythonName()}, not {typeof(T).Name}");

    /// <summary>Converts to a Python <c>bool</c>.</summary>
    public static implicit operator Value(bool v) => Of(v);
    /// <summary>Converts to a Python <c>int</c>.</summary>
    public static implicit operator Value(int v) => Of((long)v);
    /// <summary>Converts to a Python <c>int</c>.</summary>
    public static implicit operator Value(uint v) => Of((long)v);
    /// <summary>Converts to a Python <c>int</c>.</summary>
    public static implicit operator Value(long v) => Of(v);
    /// <summary>Converts to a Python <c>int</c>.</summary>
    public static implicit operator Value(ulong v) => Of(v);
    /// <summary>Converts to a Python <c>int</c>.</summary>
    public static implicit operator Value(BigInteger v) => Of(v);
    /// <summary>Converts to a Python <c>float</c>.</summary>
    public static implicit operator Value(double v) => Of(v);
    /// <summary>Converts to a Python <c>complex</c>.</summary>
    public static implicit operator Value(Complex v) => Of(v);
    /// <summary>Converts to a Python <c>str</c>; null is <c>None</c>.</summary>
    public static implicit operator Value(string? v) => Of(v);
    /// <summary>Converts to a Python <c>bytes</c> holding a copy; null is <c>None</c>.</summary>
    public static implicit operator Value(byte[]? v) => Of(v);
}

/// <summary><c>None</c>.</summary>
public sealed class NoneValue : Value
{
    internal NoneValue() { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.None;

    /// <summary><c>None</c>.</summary>
    public override string ToString() => "None";
}

/// <summary>A <c>bool</c>.</summary>
public sealed class BoolValue : Value
{
    internal static readonly BoolValue True = new(true), False = new(false);

    private BoolValue(bool v) => Value = v;

    /// <inheritdoc/>
    public override Kind Kind => Kind.Bool;

    /// <summary>The boolean.</summary>
    public bool Value { get; }

    /// <summary>The boolean.</summary>
    public static implicit operator bool(BoolValue v) => v.Value;

    /// <summary><c>True</c> or <c>False</c>.</summary>
    public override string ToString() => Value ? "True" : "False";
}

/// <summary>
/// An <c>int</c>. Python ints are arbitrary-precision: <see cref="TryGetInt64"/> reports whether
/// the value fits in a <see cref="long"/>, <see cref="ToBigInteger"/> always returns it in full.
/// </summary>
public sealed class IntValue : Value, IEquatable<IntValue>
{
    private readonly long _small;
    private readonly BigInteger? _big; // set only when the value does not fit in a long

    internal IntValue(long v) => _small = v;

    internal IntValue(BigInteger v)
    {
        if (v >= long.MinValue && v <= long.MaxValue) _small = (long)v;
        else _big = v;
    }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Int;

    /// <summary>Whether the value does not fit in a <see cref="long"/>.</summary>
    public bool IsBig => _big.HasValue;

    /// <summary>The value, when it fits in a <see cref="long"/>.</summary>
    public bool TryGetInt64(out long value)
    {
        value = _small;
        return !_big.HasValue;
    }

    /// <summary>The value as a <see cref="long"/>.</summary>
    /// <exception cref="OverflowException">The value does not fit; use <see cref="ToBigInteger"/>.</exception>
    public long ToInt64() => _big.HasValue ? throw new OverflowException("python: int does not fit in Int64") : _small;

    /// <summary>The value, whatever its magnitude.</summary>
    public BigInteger ToBigInteger() => _big ?? _small;

    /// <summary>The value as a <see cref="long"/>; throws <see cref="OverflowException"/> when it does not fit.</summary>
    public static explicit operator long(IntValue v) => v.ToInt64();

    /// <summary>The value, whatever its magnitude.</summary>
    public static implicit operator BigInteger(IntValue v) => v.ToBigInteger();

    /// <inheritdoc/>
    public bool Equals(IntValue? other) => other is not null && _small == other._small && _big == other._big;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as IntValue);

    /// <inheritdoc/>
    public override int GetHashCode() => ToBigInteger().GetHashCode();

    /// <summary>The value in decimal.</summary>
    public override string ToString() => ToBigInteger().ToString(CultureInfo.InvariantCulture);
}

/// <summary>A <c>float</c>.</summary>
public sealed class FloatValue : Value
{
    internal FloatValue(double v) => Value = v;

    /// <inheritdoc/>
    public override Kind Kind => Kind.Float;

    /// <summary>The number.</summary>
    public double Value { get; }

    /// <summary>The number.</summary>
    public static implicit operator double(FloatValue v) => v.Value;

    /// <summary>The number, in the invariant culture.</summary>
    public override string ToString() => Value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>A <c>complex</c>.</summary>
public sealed class ComplexValue : Value
{
    internal ComplexValue(Complex v) => Value = v;

    /// <inheritdoc/>
    public override Kind Kind => Kind.Complex;

    /// <summary>The number.</summary>
    public Complex Value { get; }

    /// <summary>The number.</summary>
    public static implicit operator Complex(ComplexValue v) => v.Value;

    /// <summary>The number, as <see cref="Complex"/> formats it.</summary>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A <c>str</c>. A Python str may hold lone surrogates; they cross the bridge unchanged, as the
/// same UTF-16 code units of the .NET string.
/// </summary>
public sealed class StrValue : Value
{
    internal StrValue(string v) => Value = v;

    /// <inheritdoc/>
    public override Kind Kind => Kind.Str;

    /// <summary>The text.</summary>
    public string Value { get; }

    /// <summary>The text.</summary>
    public static implicit operator string(StrValue v) => v.Value;

    /// <summary>The text.</summary>
    public override string ToString() => Value;
}

/// <summary>A <c>bytes</c>.</summary>
public sealed class BytesValue : Value
{
    private readonly byte[] _bytes;

    internal BytesValue(byte[] owned) => _bytes = owned;

    /// <inheritdoc/>
    public override Kind Kind => Kind.Bytes;

    /// <summary>The number of bytes.</summary>
    public int Length => _bytes.Length;

    /// <summary>The bytes.</summary>
    public ReadOnlySpan<byte> Span => _bytes;

    /// <summary>The bytes.</summary>
    public ReadOnlyMemory<byte> Memory => _bytes;

    /// <summary>A copy of the bytes.</summary>
    public byte[] ToArray() => _bytes.AsSpan().ToArray();

    /// <summary>The length, as <c>bytes[n]</c>.</summary>
    public override string ToString() => $"bytes[{_bytes.Length}]";
}
