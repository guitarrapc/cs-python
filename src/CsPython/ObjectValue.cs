namespace CsPython;

/// <summary>
/// A Python object that crosses the bridge by handle: everything that is not an exact immutable
/// built-in. It implements the Python object protocol; <see cref="ListValue"/>,
/// <see cref="TupleValue"/>, <see cref="DictValue"/>, <see cref="SetValue"/>,
/// <see cref="FrozenSetValue"/>, <see cref="FunctionValue"/>, <see cref="ClassValue"/> and
/// <see cref="ModuleValue"/> add the operations of their built-in type, and a plain
/// <see cref="ObjectValue"/> stands for everything else (instances, exceptions, generators, ...).
/// </summary>
/// <remarks>
/// <para>
/// The handle pins the object in the interpreter: the object lives at least as long as the
/// handle is reachable. The pin is released after the handle is garbage collected (the release
/// is queued and sent with the instance's next call) or when the instance is disposed.
/// </para>
/// <para>
/// Every method that takes a <see cref="CancellationToken"/> runs Python code in the interpreter
/// (an attribute access runs descriptors and <c>__getattr__</c>, an item access runs
/// <c>__getitem__</c>, ...), so the semantics are Python's. A Python exception is thrown as a
/// <see cref="PythonError"/>, an uncaught <c>SystemExit</c> as a <see cref="PythonExitException"/>;
/// canceling the token interrupts the code and throws <see cref="OperationCanceledException"/>.
/// </para>
/// </remarks>
public class ObjectValue : Value
{
    internal readonly Python Owner;
    internal readonly ulong Id;
    internal readonly byte WireKind;

    internal ObjectValue(Python owner, ulong id, byte wireKind, bool callable, string typeName)
    {
        Owner = owner;
        Id = id;
        WireKind = wireKind;
        Callable = callable;
        TypeName = typeName;
    }

    /// <summary>Queues the release of the handle's pin; the instance sends it with its next call.</summary>
    ~ObjectValue() => Owner.Raw.QueueRelease(Id);

    /// <inheritdoc/>
    public override Kind Kind => Kind.Object;

    /// <summary>
    /// The object's type as Python prints it: <c>list</c>, <c>collections.OrderedDict</c>,
    /// <c>__main__.Counter</c>. Known without a call.
    /// </summary>
    public string TypeName { get; }

    /// <summary><c>callable(obj)</c>. Known without a call.</summary>
    public bool Callable { get; }

    /// <summary>Whether <paramref name="obj"/> is a handle of the same Python object (Python's <c>is</c>).</summary>
    public override bool Equals(object? obj) => obj is ObjectValue o && ReferenceEquals(o.Owner, Owner) && o.Id == Id;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Owner, Id);

    /// <summary>The type name and that this is a handle; makes no call into the interpreter (use <see cref="Str"/> or <see cref="Repr"/> for Python's text).</summary>
    public override string ToString() => $"<{TypeName} object>";

    private ByteBuilder Request()
    {
        var b = new ByteBuilder();
        b.PbUInt64(1, Owner.Raw.Handle);
        b.PbUInt64(2, Id);
        return b;
    }

    private byte[] Op(int mid, ByteBuilder req, CancellationToken ct, out bool interrupted)
    {
        try
        {
            return Owner.Raw.ValueOp(mid, req, ct, out interrupted);
        }
        finally
        {
            GC.KeepAlive(this);
        }
    }

    private byte[] KeyOp(int mid, Value? key, CancellationToken ct, out bool interrupted)
    {
        var req = Request();
        req.PbBuffer(3, Owner.EncodeSingle(key).Span);
        byte[] resp = Op(mid, req, ct, out interrupted);
        GC.KeepAlive(key);
        return resp;
    }

    /// <summary><c>getattr(obj, name)</c>.</summary>
    public Value Attr(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var req = Request();
        req.PbName(3, name);
        return Owner.DecodeNodeResult(Op(Instance.MidGetAttr, req, cancellationToken, out bool i), i, cancellationToken);
    }

    /// <summary><c>setattr(obj, name, value)</c>.</summary>
    public void SetAttr(string name, Value? value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var req = Request();
        req.PbName(3, name);
        req.PbBuffer(5, Owner.EncodeSingle(value).Span);
        Owner.DecodeEmptyResult(Op(Instance.MidSetAttr, req, cancellationToken, out bool i), i, cancellationToken);
        GC.KeepAlive(value);
    }

    /// <summary><c>obj[key]</c>.</summary>
    public Value Item(Value? key, CancellationToken cancellationToken = default) =>
        Owner.DecodeNodeResult(KeyOp(Instance.MidGetItem, key, cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>obj[key] = value</c>.</summary>
    public void SetItem(Value? key, Value? value, CancellationToken cancellationToken = default)
    {
        var req = Request();
        req.PbBuffer(3, Owner.EncodeSingle(key).Span);
        req.PbBuffer(5, Owner.EncodeSingle(value).Span);
        Owner.DecodeEmptyResult(Op(Instance.MidSetItem, req, cancellationToken, out bool i), i, cancellationToken);
        GC.KeepAlive(key);
        GC.KeepAlive(value);
    }

    /// <summary><c>del obj[key]</c>.</summary>
    public void DelItem(Value? key, CancellationToken cancellationToken = default) =>
        Owner.DecodeEmptyResult(KeyOp(Instance.MidDelItem, key, cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>len(obj)</c>.</summary>
    public long Len(CancellationToken cancellationToken = default) =>
        Owner.DecodeInt64Result(Op(Instance.MidLen, Request(), cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>value in obj</c>.</summary>
    public bool Contains(Value? value, CancellationToken cancellationToken = default) =>
        Owner.DecodeBoolResult(KeyOp(Instance.MidContains, value, cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>obj(*args, **kwargs)</c>: a <see cref="Value"/> is a positional argument, a <see cref="Kwarg"/> a keyword argument.</summary>
    public Value Call(params ReadOnlySpan<Arg?> args) => Call(CancellationToken.None, args);

    /// <summary><c>obj(*args, **kwargs)</c>, interrupted when <paramref name="cancellationToken"/> is canceled.</summary>
    public Value Call(CancellationToken cancellationToken, params ReadOnlySpan<Arg?> args)
    {
        Owner.EncodeCallArgs(args, out var positional, out var keywords);
        var req = Request();
        req.PbBuffer(3, positional.Span);
        req.PbBuffer(5, keywords.Span);
        byte[] resp = Op(Instance.MidCall, req, cancellationToken, out bool i);
        KeepAlive(args);
        return Owner.DecodeNodeResult(resp, i, cancellationToken);
    }

    /// <summary><c>obj.name(*args, **kwargs)</c> in one crossing.</summary>
    public Value CallMethod(string name, params ReadOnlySpan<Arg?> args) => CallMethod(name, CancellationToken.None, args);

    /// <summary><c>obj.name(*args, **kwargs)</c> in one crossing, interrupted when <paramref name="cancellationToken"/> is canceled.</summary>
    public Value CallMethod(string name, CancellationToken cancellationToken, params ReadOnlySpan<Arg?> args)
    {
        ArgumentNullException.ThrowIfNull(name);
        Owner.EncodeCallArgs(args, out var positional, out var keywords);
        var req = Request();
        req.PbName(3, name);
        req.PbBuffer(5, positional.Span);
        req.PbBuffer(7, keywords.Span);
        byte[] resp = Op(Instance.MidCallMethod, req, cancellationToken, out bool i);
        KeepAlive(args);
        return Owner.DecodeNodeResult(resp, i, cancellationToken);
    }

    private static void KeepAlive(ReadOnlySpan<Arg?> args)
    {
        foreach (var a in args) GC.KeepAlive(a);
    }

    /// <summary><c>str(obj)</c>.</summary>
    public string Str(CancellationToken cancellationToken = default) =>
        Owner.DecodeTextResult(Op(Instance.MidStr, Request(), cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>repr(obj)</c>.</summary>
    public string Repr(CancellationToken cancellationToken = default) =>
        Owner.DecodeTextResult(Op(Instance.MidRepr, Request(), cancellationToken, out bool i), i, cancellationToken);

    /// <summary><c>isinstance(obj, cls)</c>.</summary>
    public bool IsInstance(ObjectValue cls, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cls);
        if (!ReferenceEquals(cls.Owner, Owner)) throw new ArgumentException("python: class belongs to a different Python instance", nameof(cls));
        var req = Request();
        req.PbUInt64(3, cls.Id);
        byte[] resp = Op(Instance.MidIsInstance, req, cancellationToken, out bool i);
        GC.KeepAlive(cls);
        return Owner.DecodeBoolResult(resp, i, cancellationToken);
    }

    /// <summary><c>list(obj)</c>: the elements iteration yields.</summary>
    private protected Value[] Iterate(CancellationToken ct) =>
        Owner.DecodeListResult(Op(Instance.MidIter, Request(), ct, out bool i), i, ct);

    private protected Value[] ListOp(int mid, CancellationToken ct) =>
        Owner.DecodeListResult(Op(mid, Request(), ct, out bool i), i, ct);

    private protected void ElementOp(int mid, ByteBuilder encoded, CancellationToken ct)
    {
        var req = Request();
        req.PbBuffer(3, encoded.Span);
        Owner.DecodeEmptyResult(Op(mid, req, ct, out bool i), i, ct);
    }

    private protected bool ExistsOp(int mid, Value? key, CancellationToken ct, out Value value) =>
        Owner.DecodeExistsNodeResult(KeyOp(mid, key, ct, out bool i), i, ct, out value);
}

/// <summary>A <c>list</c> (or a list subclass). Elements are read and written in place in the interpreter.</summary>
public sealed class ListValue : ObjectValue
{
    internal ListValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.List;

    /// <summary><c>l[index]</c>.</summary>
    public Value Index(long index, CancellationToken cancellationToken = default) => Item(Of(index), cancellationToken);

    /// <summary><c>l[index] = value</c>.</summary>
    public void SetIndex(long index, Value? value, CancellationToken cancellationToken = default) => SetItem(Of(index), value, cancellationToken);

    /// <summary><c>l.append(v)</c> for each value, in order, in one crossing.</summary>
    public void Append(params ReadOnlySpan<Value?> values) => Append(CancellationToken.None, values);

    /// <summary><c>l.append(v)</c> for each value, in order, in one crossing.</summary>
    public void Append(CancellationToken cancellationToken, params ReadOnlySpan<Value?> values)
    {
        Value?[] copy = values.ToArray();
        ElementOp(Instance.MidListAppend, Owner.EncodeList(copy), cancellationToken);
        GC.KeepAlive(copy);
    }

    /// <summary>Every element, in order.</summary>
    public IReadOnlyList<Value> Values(CancellationToken cancellationToken = default) => Iterate(cancellationToken);
}

/// <summary>A <c>tuple</c> (or a tuple subclass, such as a namedtuple).</summary>
public sealed class TupleValue : ObjectValue
{
    internal TupleValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Tuple;

    /// <summary><c>t[index]</c>.</summary>
    public Value Index(long index, CancellationToken cancellationToken = default) => Item(Of(index), cancellationToken);

    /// <summary>Every element, in order.</summary>
    public IReadOnlyList<Value> Values(CancellationToken cancellationToken = default) => Iterate(cancellationToken);
}

/// <summary>One key and value of a dict: what <see cref="Python.NewDict(ReadOnlySpan{DictItem})"/> takes and <see cref="DictValue.Items"/> returns.</summary>
/// <param name="Key">The key; null is <c>None</c>.</param>
/// <param name="Value">The value; null is <c>None</c>.</param>
public readonly record struct DictItem(Value? Key, Value? Value);

/// <summary>A <c>dict</c> (or a dict subclass, such as an <c>OrderedDict</c>).</summary>
public sealed class DictValue : ObjectValue
{
    internal DictValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Dict;

    /// <summary>
    /// <c>d[key]</c> with the <c>KeyError</c> folded into the result: true and the value when the
    /// key is present, false and <c>None</c> when it is not.
    /// </summary>
    public bool TryGet(Value? key, out Value value, CancellationToken cancellationToken = default) =>
        ExistsOp(Instance.MidDictGet, key, cancellationToken, out value);

    /// <summary><c>d[key] = value</c>.</summary>
    public void Set(Value? key, Value? value, CancellationToken cancellationToken = default) => SetItem(key, value, cancellationToken);

    /// <summary><c>del d[key]</c>.</summary>
    public void Delete(Value? key, CancellationToken cancellationToken = default) => DelItem(key, cancellationToken);

    /// <summary><c>list(d.keys())</c>.</summary>
    public IReadOnlyList<Value> Keys(CancellationToken cancellationToken = default) => ListOp(Instance.MidDictKeys, cancellationToken);

    /// <summary><c>list(d.values())</c>.</summary>
    public IReadOnlyList<Value> Values(CancellationToken cancellationToken = default) => ListOp(Instance.MidDictValues, cancellationToken);

    /// <summary><c>list(d.items())</c>.</summary>
    public IReadOnlyList<DictItem> Items(CancellationToken cancellationToken = default)
    {
        Value[] flat = ListOp(Instance.MidDictItems, cancellationToken);
        if (flat.Length % 2 != 0) throw new PythonHostException("python: malformed dict items result");
        var items = new DictItem[flat.Length / 2];
        for (int i = 0; i < items.Length; i++) items[i] = new DictItem(flat[2 * i], flat[2 * i + 1]);
        return items;
    }
}

/// <summary>A <c>set</c>.</summary>
public sealed class SetValue : ObjectValue
{
    internal SetValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Set;

    /// <summary><c>s.add(value)</c>.</summary>
    public void Add(Value? value, CancellationToken cancellationToken = default)
    {
        ElementOp(Instance.MidSetAdd, Owner.EncodeSingle(value), cancellationToken);
        GC.KeepAlive(value);
    }

    /// <summary><c>s.discard(value)</c>: removes the value when present; no error when it is absent.</summary>
    public void Discard(Value? value, CancellationToken cancellationToken = default)
    {
        ElementOp(Instance.MidSetDiscard, Owner.EncodeSingle(value), cancellationToken);
        GC.KeepAlive(value);
    }

    /// <summary>Every element, in the set's iteration order.</summary>
    public IReadOnlyList<Value> Values(CancellationToken cancellationToken = default) => Iterate(cancellationToken);
}

/// <summary>A <c>frozenset</c>.</summary>
public sealed class FrozenSetValue : ObjectValue
{
    internal FrozenSetValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.FrozenSet;

    /// <summary>Every element, in the set's iteration order.</summary>
    public IReadOnlyList<Value> Values(CancellationToken cancellationToken = default) => Iterate(cancellationToken);
}

/// <summary>
/// A routine: a function defined in Python, a builtin function (including one made by
/// <see cref="Python.NewFunction"/>), a bound method or a method descriptor. Invoke it with
/// <see cref="ObjectValue.Call(ReadOnlySpan{Arg})"/>.
/// </summary>
public sealed class FunctionValue : ObjectValue
{
    internal FunctionValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Function;
}

/// <summary>A class. Instantiate it with <see cref="ObjectValue.Call(ReadOnlySpan{Arg})"/>.</summary>
public sealed class ClassValue : ObjectValue
{
    internal ClassValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Class;
}

/// <summary>A module: what <see cref="Python.Import"/> returns.</summary>
public sealed class ModuleValue : ObjectValue
{
    internal ModuleValue(Python owner, ulong id, byte wireKind, bool callable, string typeName) : base(owner, id, wireKind, callable, typeName) { }

    /// <inheritdoc/>
    public override Kind Kind => Kind.Module;
}
