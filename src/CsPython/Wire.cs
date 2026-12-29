using System.Buffers.Binary;
using System.Numerics;

namespace CsPython;

/// <summary>
/// The host half of the typed value protocol (python-wasm's py.h describes the wire format):
/// little-endian binary nodes for values, result envelopes for operations. Immutable built-ins
/// cross by value with their kind, every other object by handle.
/// </summary>
internal static class Wire
{
    // Node tags.
    public const byte None = 0, Bool = 1, Int = 2, BigInt = 3, Float = 4, Complex = 5, Str = 6, Bytes = 7, Object = 8;

    // Object node kinds.
    public const byte KindObject = 0, KindList = 1, KindTuple = 2, KindDict = 3, KindSet = 4, KindFrozenSet = 5,
        KindFunction = 6, KindClass = 7, KindModule = 8;

    public const byte FlagCallable = 1;

    // Envelope statuses.
    public const byte Ok = 0, Raised = 1, Exit = 2;
}

/// <summary>Walks a response buffer with bounds checking: an overrun sets <see cref="Failed"/> and reads zeros.</summary>
internal sealed class NodeReader(byte[] data)
{
    private int _pos;

    public bool Failed { get; private set; }

    private bool Need(int n)
    {
        if (Failed || n < 0 || data.Length - _pos < n)
        {
            Failed = true;
            return false;
        }
        return true;
    }

    public byte U8() => Need(1) ? data[_pos++] : (byte)0;

    public ushort U16()
    {
        if (!Need(2)) return 0;
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(_pos));
        _pos += 2;
        return v;
    }

    public uint U32()
    {
        if (!Need(4)) return 0;
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public ulong U64()
    {
        if (!Need(8)) return 0;
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(_pos));
        _pos += 8;
        return v;
    }

    public double F64() => BitConverter.UInt64BitsToDouble(U64());

    public ReadOnlySpan<byte> Bytes(int n)
    {
        if (!Need(n)) return default;
        var s = data.AsSpan(_pos, n);
        _pos += n;
        return s;
    }

    /// <summary>A u32 length followed by that many bytes.</summary>
    public ReadOnlySpan<byte> LenBytes()
    {
        uint n = U32();
        return n > int.MaxValue ? Bytes(-1) : Bytes((int)n);
    }

    public string LenString() => PythonText.Decode(LenBytes());
}

public sealed partial class Python
{
    // ---- encoding --------------------------------------------------------------

    /// <summary>Appends the node of <paramref name="v"/>; null is None.</summary>
    internal void EncodeValue(ByteBuilder b, Value? v)
    {
        switch (v)
        {
            case null or NoneValue:
                b.U8(Wire.None);
                break;
            case BoolValue x:
                b.U8(Wire.Bool);
                b.U8(x.Value ? (byte)1 : (byte)0);
                break;
            case IntValue x:
                if (x.TryGetInt64(out long small))
                {
                    b.U8(Wire.Int);
                    b.U64((ulong)small);
                }
                else
                {
                    var big = x.ToBigInteger();
                    b.U8(Wire.BigInt);
                    b.U8(big.Sign < 0 ? (byte)1 : (byte)0);
                    b.LenBytes(BigInteger.Abs(big).ToByteArray(isUnsigned: true, isBigEndian: false));
                }
                break;
            case FloatValue x:
                b.U8(Wire.Float);
                b.F64(x.Value);
                break;
            case ComplexValue x:
                b.U8(Wire.Complex);
                b.F64(x.Value.Real);
                b.F64(x.Value.Imaginary);
                break;
            case StrValue x:
                b.U8(Wire.Str);
                PythonText.Encode(b, x.Value);
                break;
            case BytesValue x:
                b.U8(Wire.Bytes);
                b.LenBytes(x.Span);
                break;
            case ObjectValue x:
                EncodeHandle(b, x);
                break;
            default:
                throw new ArgumentException($"python: cannot encode {v.GetType().Name}");
        }
    }

    /// <summary>Appends an object node for a handle this instance owns.</summary>
    internal void EncodeHandle(ByteBuilder b, ObjectValue o)
    {
        if (!ReferenceEquals(o.Owner, this)) throw new ArgumentException("python: value belongs to a different Python instance");
        b.U8(Wire.Object);
        b.U64(o.Id);
        b.U8(o.WireKind);
        b.U8(o.Callable ? Wire.FlagCallable : (byte)0);
        b.U16(0); // the type name travels from the guest to the host only
    }

    internal ByteBuilder EncodeSingle(Value? v)
    {
        var b = new ByteBuilder();
        EncodeValue(b, v);
        return b;
    }

    /// <summary>A node list: a u32 count and the nodes.</summary>
    internal ByteBuilder EncodeList(IReadOnlyList<Value?> values)
    {
        var b = new ByteBuilder();
        b.U32((uint)values.Count);
        foreach (var v in values) EncodeValue(b, v);
        return b;
    }

    /// <summary>Splits a call's arguments into the positional node list and the keyword list.</summary>
    internal void EncodeCallArgs(ReadOnlySpan<Arg?> args, out ByteBuilder positional, out ByteBuilder keywords)
    {
        int kwCount = 0;
        foreach (var a in args)
            if (a is Kwarg) kwCount++;
        positional = new ByteBuilder();
        positional.U32((uint)(args.Length - kwCount));
        keywords = new ByteBuilder(kwCount == 0 ? 4 : 64);
        keywords.U32((uint)kwCount);
        foreach (var a in args)
        {
            if (a is Kwarg k)
            {
                PythonText.Encode(keywords, k.Name);
                EncodeValue(keywords, k.Value);
            }
            else
            {
                EncodeValue(positional, (Value?)a);
            }
        }
    }

    // ---- decoding --------------------------------------------------------------

    /// <summary>Decodes one node. An object node becomes the handle type its kind byte names.</summary>
    internal Value DecodeNode(NodeReader r)
    {
        byte tag = r.U8();
        if (r.Failed) throw Malformed("value node");
        switch (tag)
        {
            case Wire.None:
                return Value.None;
            case Wire.Bool:
                return Value.Of(r.U8() != 0);
            case Wire.Int:
                return new IntValue((long)r.U64());
            case Wire.BigInt:
            {
                bool negative = r.U8() != 0;
                var magnitude = new BigInteger(r.LenBytes(), isUnsigned: true, isBigEndian: false);
                if (r.Failed) throw Malformed("bigint node");
                return new IntValue(negative ? -magnitude : magnitude);
            }
            case Wire.Float:
                return new FloatValue(r.F64());
            case Wire.Complex:
            {
                double re = r.F64(), im = r.F64();
                return new ComplexValue(new Complex(re, im));
            }
            case Wire.Str:
            {
                string s = r.LenString();
                if (r.Failed) throw Malformed("str node");
                return new StrValue(s);
            }
            case Wire.Bytes:
            {
                byte[] bytes = r.LenBytes().ToArray();
                if (r.Failed) throw Malformed("bytes node");
                return new BytesValue(bytes);
            }
            case Wire.Object:
            {
                ulong id = r.U64();
                byte kind = r.U8();
                byte flags = r.U8();
                string typeName = PythonText.Decode(r.Bytes(r.U16()));
                if (r.Failed) throw Malformed("object node");
                bool callable = (flags & Wire.FlagCallable) != 0;
                return kind switch
                {
                    Wire.KindList => new ListValue(this, id, kind, callable, typeName),
                    Wire.KindTuple => new TupleValue(this, id, kind, callable, typeName),
                    Wire.KindDict => new DictValue(this, id, kind, callable, typeName),
                    Wire.KindSet => new SetValue(this, id, kind, callable, typeName),
                    Wire.KindFrozenSet => new FrozenSetValue(this, id, kind, callable, typeName),
                    Wire.KindFunction => new FunctionValue(this, id, kind, callable, typeName),
                    Wire.KindClass => new ClassValue(this, id, kind, callable, typeName),
                    Wire.KindModule => new ModuleValue(this, id, kind, callable, typeName),
                    _ => new ObjectValue(this, id, kind, callable, typeName),
                };
            }
            default:
                throw new PythonHostException($"python: unknown value node tag {tag}");
        }
    }

    private static PythonHostException Malformed(string what) => new("python: malformed " + what);

    /// <summary>
    /// Consumes an envelope's status byte and returns with the reader at the ok payload. A raised
    /// envelope is thrown as a <see cref="PythonError"/> (or as the cancellation when the watchdog
    /// fired), a caught SystemExit as a <see cref="PythonExitException"/>.
    /// </summary>
    private void DecodeEnvelope(NodeReader r, bool interrupted, CancellationToken ct)
    {
        switch (r.U8())
        {
            case Wire.Ok when !r.Failed:
                return;
            case Wire.Raised:
                var error = DecodeRaised(r);
                if (interrupted) throw new OperationCanceledException(ct);
                throw error;
            case Wire.Exit:
                int code = (int)r.U32();
                if (r.Failed) throw Malformed("result envelope");
                throw new PythonExitException(code);
            default:
                throw Malformed("result envelope");
        }
    }

    /// <summary>The raised payload: type, message, traceback and the exception instance (a handle, or none for a failure of the bridge).</summary>
    private PythonError DecodeRaised(NodeReader r)
    {
        string type = r.LenString(), message = r.LenString(), traceback = r.LenString();
        if (r.Failed) throw Malformed("raised envelope");
        return new PythonError(type, message, traceback, DecodeNode(r) as ObjectValue);
    }

    internal Value DecodeNodeResult(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        return DecodeNode(r);
    }

    internal Value[] DecodeListResult(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        uint count = r.U32();
        if (r.Failed || count > (uint)resp.Length) throw Malformed("node list");
        var values = new Value[count];
        for (int i = 0; i < values.Length; i++) values[i] = DecodeNode(r);
        return values;
    }

    internal long DecodeInt64Result(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        long v = (long)r.U64();
        return r.Failed ? throw Malformed("result envelope") : v;
    }

    internal bool DecodeBoolResult(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        bool v = r.U8() != 0;
        return r.Failed ? throw Malformed("result envelope") : v;
    }

    internal string DecodeTextResult(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        string s = r.LenString();
        return r.Failed ? throw Malformed("result envelope") : s;
    }

    internal void DecodeEmptyResult(byte[] resp, bool interrupted, CancellationToken ct) =>
        DecodeEnvelope(new NodeReader(resp), interrupted, ct);

    internal bool DecodeExistsNodeResult(byte[] resp, bool interrupted, CancellationToken ct, out Value value)
    {
        var r = new NodeReader(resp);
        DecodeEnvelope(r, interrupted, ct);
        bool exists = r.U8() != 0;
        value = DecodeNode(r);
        return exists;
    }

    /// <summary>py_eval's envelope: the result node, the raised exception or the exit code, followed either way by the captured stdout and stderr.</summary>
    private PythonResult DecodeEvalResult(byte[] resp, bool interrupted, CancellationToken ct)
    {
        var r = new NodeReader(resp);
        Value value = Value.None;
        Exception? error = null;
        switch (r.U8())
        {
            case Wire.Ok when !r.Failed:
                value = DecodeNode(r);
                break;
            case Wire.Raised:
                error = DecodeRaised(r);
                if (interrupted) throw new OperationCanceledException(ct);
                break;
            case Wire.Exit:
                error = new PythonExitException((int)r.U32());
                break;
            default:
                throw Malformed("eval envelope");
        }
        string stdout = PythonText.DecodeLossy(r.LenBytes());
        string stderr = PythonText.DecodeLossy(r.LenBytes());
        if (r.Failed) throw Malformed("eval envelope");
        return new PythonResult(value, error, stdout, stderr);
    }
}
