using Blueprint.SourceGenerator.Emit;
using Blueprint.SourceGenerator.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Blueprint.SourceGenerator.Generators.ApiResources;

/// <summary>
/// Plans the body of a resource's <c>WalkChildren</c> override: one <c>ResourceWalker.WalkProperty</c> call for each property that may be, or hold,
/// another resource, so the host's link step can link it as it links the response content.
/// </summary>
/// <remarks>
/// <para>
/// The walk is decided here, at compile time, from each property's declared type, so the host neither reflects over a
/// resource nor reads the serializer's metadata to find what it holds. The runtime walker decides what a value handed to it is
/// (a resource, a collection to enumerate, or neither), so a property is handed over whenever its type could hold a resource:
/// </para>
/// <list type="bullet">
/// <item>a resource or resource collection (<c>ILinkableResource</c>, <c>IApiResourceCollection</c>), <see cref="object"/>,
/// an interface outside <c>System</c>, or a type parameter that may be a reference type, which is handed over as it is. An
/// interface whose own members may hold a resource is also entered through them, and a resource collection whose items are
/// plain classes that hold one has each item entered, since the walker passes over a value that is not a resource;</item>
/// <item>a collection of those, which is handed over as it is and enumerated by the walker, unless the walker could not take
/// it as materialised (an <c>ICollection&lt;T&gt;</c> alone) or its items are collections, whose items are then handed over
/// one by one;</item>
/// <item>a dictionary, or a collection of plain classes, that holds one, which is enumerated here;</item>
/// <item>a plain class or struct outside <c>System</c> (an <c>Expandable&lt;T&gt;</c> included) that has such a property,
/// whose properties are handed over in turn. A plain class already on the path (an <c>Address</c> with a <c>Previous</c>
/// <c>Address</c>) is not entered again, so a recursive plain class is walked one level deep.</item>
/// </list>
/// <para>
/// A property the serializer never writes (<c>[JsonIgnore]</c> with no condition, or <c>Always</c>) is skipped: it shows no
/// links. A property that is a deferred sequence which may hold a resource (an <c>IEnumerable&lt;T&gt;</c>,
/// <c>IQueryable&lt;T&gt;</c> or <c>IAsyncEnumerable&lt;T&gt;</c> that is not a collection) is not handed over but reported
/// (BP015): it may be built again when the serializer enumerates it, so the resources linked here would not be the ones
/// written. Each call passes the property's path, so the walker can name it when a value it cannot see into at compile time
/// (through <see cref="object"/> or an interface) turns out to be such a sequence.
/// </para>
/// </remarks>
internal sealed class ChildWalkPlanner
{
    private const string ApiResourceName = "Blueprint.Model.ApiResource";
    private const string LinkableResourceName = "Blueprint.Model.ILinkableResource";
    private const string ResourceCollectionName = "Blueprint.Model.IApiResourceCollection";
    private const string JsonIgnoreAttributeName = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonIncludeAttributeName = "System.Text.Json.Serialization.JsonIncludeAttribute";
    private const string JsonPropertyNameAttributeName = "System.Text.Json.Serialization.JsonPropertyNameAttribute";

    // JsonIgnoreCondition.Always, the condition a [JsonIgnore] with none named has.
    private const int JsonIgnoreAlways = 1;

    private readonly Dictionary<ITypeSymbol, HoldKind> _kinds = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _emitting = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _checkingItems = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _emittingCollections = new(SymbolEqualityComparer.Default);
    private readonly List<DeferredSequence> _deferredSequences;
    private readonly INamedTypeSymbol _resource;

    // Each type being classified, with its depth in the classification under way.
    private readonly Dictionary<ITypeSymbol, int> _classifying = new(SymbolEqualityComparer.Default);

    // The depth of the shallowest type still being classified that a classification under way took to hold nothing.
    private int _shallowestAssumed = int.MaxValue;
    private Location? _location;
    private int _variableIndex;

    private ChildWalkPlanner(INamedTypeSymbol resource, List<DeferredSequence> deferredSequences)
    {
        this._resource = resource;
        this._deferredSequences = deferredSequences;
    }

    private enum HoldKind
    {
        /// <summary>Cannot hold a resource.</summary>
        None,

        /// <summary>May be a resource, or a collection of them: handed to the walker as it is.</summary>
        Walk,

        /// <summary>A materialised collection whose items are entered here.</summary>
        Enumerate,

        /// <summary>A plain class or struct with a property that may hold a resource.</summary>
        Enter,
    }

    /// <summary>
    /// Renders the statements of <paramref name="resource"/>'s <c>WalkChildren</c> override, unindented, or returns
    /// <see langword="null"/> when no property of it may hold a resource.
    /// </summary>
    /// <param name="resource">The concrete resource type.</param>
    /// <param name="deferredSequences">Receives each property, at any depth, that is a deferred sequence which may hold a
    /// resource: it is not handed over, and the generator reports it (BP015).</param>
    /// <returns>The statements, or <see langword="null"/>.</returns>
    public static string? Plan(INamedTypeSymbol resource, List<DeferredSequence> deferredSequences)
    {
        var planner = new ChildWalkPlanner(resource, deferredSequences);
        var writer = new SourceWriter(IndentStyle.Spaces);

        planner._emitting.Add(resource);

        var walked = false;

        foreach (var property in planner.GetWrittenProperties(resource))
        {
            planner._location = property.Locations.FirstOrDefault(static l => l.IsInSource);
            if (Read("this", resource, property) is { } read)
            {
                walked |= planner.Emit(writer, property.Type, read, property.Name);
            }
        }

        // A resource that is itself a collection of plain classes holding resources (one returned as the content) enters
        // each item: the walker enumerates its items but passes over any that is not a resource.
        planner._location = resource.Locations.FirstOrDefault(static l => l.IsInSource);
        walked |= planner.EmitResourceCollectionItems(writer, resource, "this", "Values");

        return walked ? writer.Render() : null;
    }

    /// <summary>
    /// Whether <paramref name="resource"/> declares its own <c>WalkChildren</c> override, which the generator then
    /// leaves as it is, or inherits one sealed against overriding, which no generated override could replace: that walk
    /// is the one its author chose for the whole hierarchy below it.
    /// </summary>
    /// <param name="resource">The resource type.</param>
    /// <returns><see langword="true"/> when the resource overrides it itself, or a base seals it.</returns>
    public static bool OverridesWalk(INamedTypeSymbol resource)
    {
        if (resource.GetMembers("WalkChildren").OfType<IMethodSymbol>().Any(static m => m.IsOverride))
        {
            return true;
        }

        for (var current = resource.BaseType; current is not null; current = current.BaseType)
        {
            if (current.GetMembers("WalkChildren").OfType<IMethodSymbol>().Any(static m => m.IsSealed))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes <paramref name="rendered"/>, statements a <see cref="SourceWriter"/> rendered unindented, at the indentation of
    /// <paramref name="writer"/>.
    /// </summary>
    /// <param name="writer">The writer to append to.</param>
    /// <param name="rendered">The rendered statements.</param>
    public static void AppendRendered(ICodeWriter writer, string rendered)
    {
        foreach (var line in rendered.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            writer.AppendLine(line);
        }
    }

    private bool Emit(ICodeWriter writer, ITypeSymbol type, string expression, string path)
    {
        type = Unwrap(type);

        if (this.IsDeferredSequenceOfResources(type))
        {
            this._deferredSequences.Add(new DeferredSequence(path, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), this._location));
            return false;
        }

        switch (this.Classify(type))
        {
            case HoldKind.Walk:
                writer.AppendLine($"walker.WalkProperty({expression}, \"{path}\");");
                this.EmitWalkBeyond(writer, type, expression, path);
                return true;

            case HoldKind.Enumerate:
                return this.EmitEnumeration(writer, type, expression, path);

            case HoldKind.Enter:
                return this.EmitEntry(writer, type, expression, path);

            default:
                return false;
        }
    }

    /// <summary>
    /// Writes what the walker cannot reach on its own from a value it is handed: the members of an interface that expose a
    /// resource (the value may be a plain class, which the walker passes over), and the plain classes a resource collection
    /// holds (whose items the walker enumerates but does not enter).
    /// </summary>
    private void EmitWalkBeyond(ICodeWriter writer, ITypeSymbol type, string expression, string path)
    {
        if (type.TypeKind == TypeKind.Interface && !IsResource(type))
        {
            this.EmitEntry(writer, type, expression, path);
            return;
        }

        this.EmitResourceCollectionItems(writer, type, expression, path);
    }

    /// <summary>
    /// Whether <paramref name="type"/> is an interface, not a resource's, through whose own members a resource may be
    /// reached: the value behind it may be a plain class, which the walker passes over, so it is entered here.
    /// </summary>
    private bool EntersThroughInterface(ITypeSymbol type)
    {
        return type.TypeKind == TypeKind.Interface
            && !IsResource(type)
            && this.GetWrittenProperties(type).Any(p => this.Classify(p.Type) != HoldKind.None);
    }

    /// <summary>
    /// Whether a value of <paramref name="itemType"/>, as an item, needs what the walker cannot do on its own planned here:
    /// a plain class (or a collection of them) to enter, an interface to enter through its members, or a resource
    /// collection, at any depth, whose items need one of those.
    /// </summary>
    private bool NeedsItemsPlanned(ITypeSymbol itemType)
    {
        if (this.Classify(itemType) is HoldKind.Enter or HoldKind.Enumerate || this.EntersThroughInterface(itemType))
        {
            return true;
        }

        // A resource collection of resource collections of itself, or of ever larger constructions of itself, would
        // otherwise recurse without end.
        if (GetResourceCollectionItemType(itemType) is not { } nestedItemType
            || IsOnPath(this._checkingItems, itemType)
            || !this._checkingItems.Add(itemType))
        {
            return false;
        }

        try
        {
            return this.NeedsItemsPlanned(nestedItemType);
        }
        finally
        {
            this._checkingItems.Remove(itemType);
        }
    }

    /// <summary>
    /// Writes the entry of each item of a resource collection whose items are plain classes (or interfaces of them) that
    /// hold resources, which the walker enumerates but does not enter. Returns whether anything was written.
    /// </summary>
    private bool EmitResourceCollectionItems(ICodeWriter writer, ITypeSymbol type, string expression, string path)
    {
        // A resource collection reached again within its own items (a ListApiResource<List<R>> that is R), or as a larger
        // construction of itself, is handed to the walker there and walks its own items through its WalkChildren, so its
        // items are planned once, at the first.
        if (GetResourceCollectionItemType(type) is not { } itemType
            || IsOnPath(this._emittingCollections, type)
            || !this._emittingCollections.Add(type))
        {
            return false;
        }

        try
        {
            return this.EmitResourceCollectionItems(writer, itemType, expression, path, this.NeedsItemsPlanned(itemType));
        }
        finally
        {
            this._emittingCollections.Remove(type);
        }
    }

    private bool EmitResourceCollectionItems(ICodeWriter writer, ITypeSymbol itemType, string expression, string path, bool needsItemsPlanned)
    {
        if (!needsItemsPlanned)
        {
            return false;
        }

        var index = this._variableIndex++;
        var collection = $"collection{index}";
        var item = $"item{index}";
        var typedItem = $"typedItem{index}";
        var body = new SourceWriter(IndentStyle.Spaces);

        if (!this.Emit(body, itemType, typedItem, path))
        {
            return false;
        }

        var rendered = body.Render();
        var itemTypeName = itemType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        writer.If(
            $"{expression} is global::{ResourceCollectionName} {collection}",
            ifWriter => ifWriter.Block(
                $"foreach (var {item} in {collection}.GetEnumerable())",
                loopWriter => loopWriter.If($"{item} is {itemTypeName} {typedItem}", itemWriter => AppendRendered(itemWriter, rendered))));

        return true;
    }

    /// <summary>
    /// The item type of a resource collection (<c>ListApiResource&lt;T&gt;</c>, <c>PagedApiResource&lt;T&gt;</c> or one of the
    /// consumer's own), read from the element type of its public <c>Values</c>, or <see langword="null"/> when
    /// <paramref name="type"/> is no resource collection or declares no such property.
    /// </summary>
    private static ITypeSymbol? GetResourceCollectionItemType(ITypeSymbol type)
    {
        if (!type.AllInterfaces.Any(static i => i.ToDisplayString() == ResourceCollectionName))
        {
            return null;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            var values = current.GetMembers("Values").OfType<IPropertySymbol>()
                .FirstOrDefault(static p => p.DeclaredAccessibility == Accessibility.Public && !p.IsStatic);

            if (values is not null)
            {
                return GetElementType(values.Type) is { } elementType ? Unwrap(elementType) : null;
            }
        }

        return null;
    }

    private bool EmitEnumeration(ICodeWriter writer, ITypeSymbol type, string expression, string path)
    {
        var elementType = GetElementType(type)!;
        var (itemType, valueSuffix) = GetItemType(elementType);
        var index = this._variableIndex++;
        var items = $"items{index}";
        var item = $"item{index}";

        // Rendered on its own first, so a collection whose items turn out to hold nothing on this path writes no loop.
        var body = new SourceWriter(IndentStyle.Spaces);

        if (!this.Emit(body, itemType, item + valueSuffix, path))
        {
            return false;
        }

        var rendered = body.Render();

        // Only a materialised collection reaches here (a deferred one is BP015), so enumerating it is safe.
        writer.If(
            $"{expression} is {{ }} {items}",
            ifWriter => ifWriter.Block($"foreach (var {item} in {items})", loopWriter => AppendRendered(loopWriter, rendered)));

        return true;
    }

    private bool EmitEntry(ICodeWriter writer, ITypeSymbol type, string expression, string path)
    {
        // A plain class already being entered on this path is not entered again, which ends a recursive one. So is another
        // construction of a generic one on the path (a Holder<List<T>> inside a Holder<T>), which would otherwise grow
        // without end.
        if (IsOnPath(this._emitting, type) || !this._emitting.Add(type))
        {
            return false;
        }

        try
        {
            var holder = $"holder{this._variableIndex++}";
            var body = new SourceWriter(IndentStyle.Spaces);
            var any = false;

            foreach (var property in this.GetWrittenProperties(type))
            {
                if (Read(holder, type, property) is { } read)
                {
                    any |= this.Emit(body, property.Type, read, $"{path}.{property.Name}");
                }
            }

            if (any)
            {
                var rendered = body.Render();

                writer.If($"{expression} is {{ }} {holder}", entryWriter => AppendRendered(entryWriter, rendered));
            }

            return any;
        }
        finally
        {
            this._emitting.Remove(type);
        }
    }

    /// <summary>
    /// Whether <paramref name="type"/> is a sequence that may hold a resource but is not known to be materialised: an
    /// <c>IEnumerable&lt;T&gt;</c>, <c>IQueryable&lt;T&gt;</c> or <c>IAsyncEnumerable&lt;T&gt;</c> that is neither an array
    /// nor a collection. Such a sequence may be built again each time it is enumerated, so the resources a link step found
    /// in it would not be the ones the serializer writes.
    /// </summary>
    private bool IsDeferredSequenceOfResources(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol)
        {
            return false;
        }

        var elementType = GetAsyncElementType(type) ?? (IsMaterialised(type) ? null : GetElementType(type));

        return elementType is not null && this.Classify(GetItemType(elementType).ItemType) != HoldKind.None;
    }

    private static bool IsNonGenericCollection(ITypeSymbol type)
    {
        static bool IsCollection(ITypeSymbol candidate)
        {
            return candidate.ToDisplayString() == "System.Collections.ICollection";
        }

        return type is not IArrayTypeSymbol && (IsCollection(type) || type.AllInterfaces.Any(IsCollection));
    }

    private static bool IsMaterialised(ITypeSymbol type)
    {
        static bool IsCollection(ITypeSymbol candidate)
        {
            return candidate.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_ICollection_T
                    or SpecialType.System_Collections_Generic_IReadOnlyCollection_T
                || candidate.ToDisplayString() == "System.Collections.ICollection";
        }

        return IsCollection(type) || type.AllInterfaces.Any(IsCollection);
    }

    /// <summary>
    /// Whether the runtime walker takes a value of <paramref name="type"/> as materialised without reflecting over it: an array,
    /// a non-generic <c>ICollection</c>, or an <c>IReadOnlyCollection&lt;T&gt;</c> of a reference type, which converts to
    /// <c>IReadOnlyCollection&lt;object&gt;</c>. An <c>ICollection&lt;T&gt;</c> alone does not convert, so its items are
    /// handed over one by one instead.
    /// </summary>
    private static bool WalkerTakesAsMaterialised(ITypeSymbol type, ITypeSymbol itemType)
    {
        static bool IsNonGenericCollection(ITypeSymbol candidate)
        {
            return candidate.ToDisplayString() == "System.Collections.ICollection";
        }

        static bool IsReadOnlyCollection(ITypeSymbol candidate)
        {
            return candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyCollection_T;
        }

        return type is IArrayTypeSymbol
            || IsNonGenericCollection(type)
            || type.AllInterfaces.Any(IsNonGenericCollection)
            || (itemType.IsReferenceType && (IsReadOnlyCollection(type) || type.AllInterfaces.Any(IsReadOnlyCollection)));
    }

    private static ITypeSymbol? GetAsyncElementType(ITypeSymbol type)
    {
        static bool IsAsyncEnumerable(ITypeSymbol candidate)
        {
            return candidate is INamedTypeSymbol { IsGenericType: true } named
                && named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IAsyncEnumerable<T>";
        }

        if (IsAsyncEnumerable(type))
        {
            return ((INamedTypeSymbol)type).TypeArguments[0];
        }

        return type.AllInterfaces.FirstOrDefault(IsAsyncEnumerable)?.TypeArguments[0];
    }

    private HoldKind Classify(ITypeSymbol type)
    {
        type = Unwrap(type);

        if (this._kinds.TryGetValue(type, out var known))
        {
            return known;
        }

        // A type being classified further up is taken to hold nothing through this path; its own classification decides.
        // Another construction of a generic type being classified counts as that type, or a recursion through ever larger
        // constructions (a Holder<List<T>> inside a Holder<T>) would never end.
        if (this._classifying.TryGetValue(type, out var ancestorDepth) || this.TryGetGenericAncestorDepth(type, out ancestorDepth))
        {
            this._shallowestAssumed = Math.Min(this._shallowestAssumed, ancestorDepth);
            return HoldKind.None;
        }

        var depth = this._classifying.Count;

        this._classifying.Add(type, depth);

        var kind = this.ClassifyCore(type);

        this._classifying.Remove(type);

        // "Holds nothing" may rest on an ancestor taken to hold nothing while it was still being classified, which its own
        // classification can overturn, so that answer is not remembered. Any other answer stands whatever the ancestor turns
        // out to hold, as does one that rested only on this type or a type below it.
        if (kind != HoldKind.None || this._shallowestAssumed >= depth)
        {
            this._kinds[type] = kind;
        }

        if (this._shallowestAssumed >= depth)
        {
            this._shallowestAssumed = int.MaxValue;
        }

        return kind;
    }

    private bool TryGetGenericAncestorDepth(ITypeSymbol type, out int depth)
    {
        depth = int.MaxValue;

        if (type is not INamedTypeSymbol { IsGenericType: true } named)
        {
            return false;
        }

        foreach (var entry in this._classifying)
        {
            if (entry.Key is INamedTypeSymbol { IsGenericType: true } ancestor
                && SymbolEqualityComparer.Default.Equals(ancestor.OriginalDefinition, named.OriginalDefinition)
                && GetNestingDepth(named) > GetNestingDepth(ancestor))
            {
                depth = Math.Min(depth, entry.Value);
            }
        }

        return depth != int.MaxValue;
    }

    private static bool IsOnPath(HashSet<ITypeSymbol> path, ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsGenericType: true } named
            && path.Any(entry => entry is INamedTypeSymbol { IsGenericType: true } onPath
                && SymbolEqualityComparer.Default.Equals(onPath.OriginalDefinition, named.OriginalDefinition)
                && GetNestingDepth(named) > GetNestingDepth(onPath));
    }

    /// <summary>
    /// How deeply <paramref name="type"/>'s type arguments nest (<c>Holder&lt;List&lt;int&gt;&gt;</c> is 2). A construction of
    /// a generic type on the path that nests more deeply is one recursion makes larger without end (a
    /// <c>Holder&lt;List&lt;T&gt;&gt;</c> inside a <c>Holder&lt;T&gt;</c>), while one that nests no more deeply is finite (the
    /// <c>Holder&lt;ChildResource&gt;</c> inside a <c>Holder&lt;Holder&lt;ChildResource&gt;&gt;</c>), so only the first is cut
    /// short.
    /// </summary>
    private static int GetNestingDepth(ITypeSymbol type)
    {
        return type switch
        {
            // A class nested in a generic type is generic through its container alone, with no type arguments of its own,
            // so the container's are counted too: Outer<List<T>>.Holder nests more deeply than Outer<T>.Holder.
            INamedTypeSymbol { IsGenericType: true } named => Math.Max(
                named.TypeArguments.Length == 0 ? 0 : 1 + named.TypeArguments.Max(GetNestingDepth),
                named.ContainingType is { } container ? GetNestingDepth(container) : 0),
            IArrayTypeSymbol array => 1 + GetNestingDepth(array.ElementType),
            _ => 0,
        };
    }

    private HoldKind ClassifyCore(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol typeParameter)
        {
            return typeParameter.HasValueTypeConstraint || typeParameter.HasUnmanagedTypeConstraint ? HoldKind.None : HoldKind.Walk;
        }

        if (type.SpecialType == SpecialType.System_Object)
        {
            return HoldKind.Walk;
        }

        if (type.SpecialType != SpecialType.None || type.TypeKind is TypeKind.Enum or TypeKind.Delegate or TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            return HoldKind.None;
        }

        if (IsResource(type))
        {
            return HoldKind.Walk;
        }

        if (GetElementType(type) is { } elementType)
        {
            var (itemType, valueSuffix) = GetItemType(elementType);

            return this.Classify(itemType) switch
            {
                HoldKind.None => HoldKind.None,

                // A collection of resources is handed over whole when the walker will take it as materialised: the walker
                // enumerates it. Otherwise its items are handed over one by one, as are items that are collections, so that a
                // deferred one is reported.
                HoldKind.Walk when valueSuffix.Length == 0
                    && GetElementType(itemType) is null
                    && !this.EntersThroughInterface(itemType)
                    && !(GetResourceCollectionItemType(itemType) is not null && this.NeedsItemsPlanned(itemType))
                    && GetAsyncElementType(itemType) is null
                    && WalkerTakesAsMaterialised(type, itemType) => HoldKind.Walk,
                _ => HoldKind.Enumerate,
            };
        }

        // An async sequence is never materialised, but a holder with one is entered so that it is reported (BP015).
        if (GetAsyncElementType(type) is { } asyncElementType)
        {
            return this.Classify(GetItemType(asyncElementType).ItemType) == HoldKind.None ? HoldKind.None : HoldKind.Walk;
        }

        // A non-generic collection (an ArrayList, a Hashtable) has no element type to plan from: it is handed over whole,
        // and the walker enumerates it, or a dictionary's values.
        if (IsNonGenericCollection(type))
        {
            return HoldKind.Walk;
        }

        if (type.ContainingNamespace.IsSystemNamespace())
        {
            return HoldKind.None;
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            // A resource may implement an interface of the consumer's own.
            return HoldKind.Walk;
        }

        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return HoldKind.None;
        }

        foreach (var property in this.GetWrittenProperties(type))
        {
            if (this.Classify(property.Type) != HoldKind.None)
            {
                return HoldKind.Enter;
            }
        }

        return HoldKind.None;
    }

    private static bool IsResource(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var display = named.ToDisplayString();

        return display is LinkableResourceName or ResourceCollectionName
            || named.ImplementsInterface(LinkableResourceName)
            || named.ImplementsInterface(ResourceCollectionName);
    }

    /// <summary>
    /// The <c>T</c> of the <c>IEnumerable&lt;T&gt;</c> <paramref name="type"/> is, or <see langword="null"/> when it is no
    /// generic sequence.
    /// </summary>
    private static ITypeSymbol? GetElementType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return array.ElementType;
        }

        if (IsGenericEnumerable(type))
        {
            return ((INamedTypeSymbol)type).TypeArguments[0];
        }

        foreach (var candidate in type.AllInterfaces)
        {
            if (IsGenericEnumerable(candidate))
            {
                return candidate.TypeArguments[0];
            }
        }

        return null;
    }

    private static bool IsGenericEnumerable(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsGenericType: true } named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T;
    }

    /// <summary>
    /// The type an item of a sequence holds its resource in: a dictionary's value, which is read from <c>.Value</c>, or the
    /// item itself.
    /// </summary>
    private static (ITypeSymbol ItemType, string ValueSuffix) GetItemType(ITypeSymbol elementType)
    {
        return elementType is INamedTypeSymbol { IsGenericType: true, Name: "KeyValuePair" } pair
            && pair.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
                ? (pair.TypeArguments[1], ".Value")
                : (elementType, string.Empty);
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;
    }

    /// <summary>
    /// The instance properties of <paramref name="type"/> the serializer writes, most derived first and each JSON name
    /// once, stopping at <c>ApiResource</c>, whose own members (<c>$links</c> among them) hold no resource.
    /// </summary>
    /// <remarks>
    /// Chosen as System.Text.Json chooses them (and as the app's serializer contract does): a property hides a base one only
    /// when it is one the serializer considers (public, or <c>[JsonInclude]</c>) and has the same JSON name, so a private
    /// property hiding a public one leaves the public one written, and a hiding property renamed with
    /// <c>[JsonPropertyName]</c> leaves both written. An overridden property is written once, as its override.
    /// </remarks>
    private IEnumerable<IPropertySymbol> GetWrittenProperties(ITypeSymbol type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var overridden = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);

        // An interface has no base type: the interfaces it extends declare the rest of what it exposes.
        var declaringTypes = type.TypeKind == TypeKind.Interface
            ? new[] { type }.Concat(type.AllInterfaces)
            : BaseTypesAndSelf(type);

        foreach (var current in declaringTypes)
        {
            if (IsBlueprintResource(current))
            {
                yield break;
            }

            foreach (var member in current.GetMembers())
            {
                if (member is not IPropertySymbol { IsStatic: false, IsIndexer: false, GetMethod: { } getter } property
                    || overridden.Contains(property))
                {
                    continue;
                }

                for (var overriddenProperty = property.OverriddenProperty; overriddenProperty is not null; overriddenProperty = overriddenProperty.OverriddenProperty)
                {
                    overridden.Add(overriddenProperty);
                }

                var included = HasJsonInclude(property);

                // A property the serializer does not consider takes no name, so it hides nothing.
                if (!(IsPublic(property, getter) || included) || !names.Add(GetJsonName(property)))
                {
                    continue;
                }

                if (!IsNeverWritten(property) && (IsPublic(property, getter) || this.CanReach(type, getter)))
                {
                    yield return property;
                }
            }
        }
    }

    private static IEnumerable<ITypeSymbol> BaseTypesAndSelf(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    /// <summary>
    /// Whether <paramref name="type"/> is <c>ApiResource</c> or one of Blueprint's own resources built on it
    /// (<c>ListApiResource&lt;T&gt;</c>, <c>PagedApiResource&lt;T&gt;</c>), whose members a resource deriving from it does not
    /// hand over: <c>ApiResource</c>'s hold no resource, and a collection's items are enumerated by the walker itself.
    /// </summary>
    private static bool IsBlueprintResource(ITypeSymbol type)
    {
        if (type.ContainingNamespace?.ToDisplayString() != "Blueprint.Model")
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == ApiResourceName)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPublic(IPropertySymbol property, IMethodSymbol getter)
    {
        return property.DeclaredAccessibility == Accessibility.Public && getter.DeclaredAccessibility == Accessibility.Public;
    }

    private static string GetJsonName(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == JsonPropertyNameAttributeName
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is string name)
            {
                return name;
            }
        }

        return property.Name;
    }

    /// <summary>
    /// Renders a read of <paramref name="property"/> from <paramref name="target"/>, a value of <paramref name="type"/>, or
    /// <see langword="null"/> when no read of it compiles. A property the plain name would not resolve to (one a more
    /// derived member of the same name hides, as one the serializer still writes may be, or one of two an interface
    /// inherits under the same name) is read through a cast to the type that declares it; a protected one, which C# lets
    /// the resource read only through itself, is read through <c>base</c> instead, when that resolves to it.
    /// </summary>
    private static string? Read(string target, ITypeSymbol type, IPropertySymbol property)
    {
        var name = Escape(property.Name);

        if (!IsHiddenOrAmbiguous(type, property))
        {
            return $"{target}.{name}";
        }

        if (property.GetMethod?.DeclaredAccessibility is Accessibility.Protected or Accessibility.ProtectedAndInternal or Accessibility.ProtectedOrInternal)
        {
            return target == "this" && SymbolEqualityComparer.Default.Equals(FindFromBase(type, property.Name), property) ? $"base.{name}" : null;
        }

        return $"(({property.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){target}).{name}";
    }

    private static bool IsHiddenOrAmbiguous(ITypeSymbol type, IPropertySymbol property)
    {
        bool DeclaresAnother(ITypeSymbol declaring)
        {
            return declaring.GetMembers(property.Name).Any(m => !SymbolEqualityComparer.Default.Equals(m, property));
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            return new[] { type }.Concat(type.AllInterfaces).Any(DeclaresAnother);
        }

        for (var current = type; current is not null && !SymbolEqualityComparer.Default.Equals(current, property.ContainingType); current = current.BaseType)
        {
            if (DeclaresAnother(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The member <c>base.<paramref name="name"/></c> resolves to from <paramref name="type"/>: the first of that name in
    /// its base types.
    /// </summary>
    private static ISymbol? FindFromBase(ITypeSymbol type, string name)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).FirstOrDefault() is { } member)
            {
                return member;
            }
        }

        return null;
    }

    private static bool HasJsonInclude(IPropertySymbol property)
    {
        return property.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == JsonIncludeAttributeName);
    }

    /// <summary>
    /// Whether the generated walk, written into the resource being planned, can read a property through
    /// <paramref name="getter"/> of a value of <paramref name="declaringType"/>: an internal one in the resource's own
    /// assembly, or any one of the resource itself, which the walk reads through <c>this</c>: its own of any kind, and an
    /// inherited protected one, or one that also needs the resource's assembly (internal, private protected) when the
    /// base declaring it is in that assembly. The serializer writes a non-public property marked <c>[JsonInclude]</c>, so
    /// it is walked wherever the walk can read it.
    /// </summary>
    private bool CanReach(ITypeSymbol declaringType, IMethodSymbol getter)
    {
        var inResourceAssembly = SymbolEqualityComparer.Default.Equals(getter.ContainingAssembly, this._resource.ContainingAssembly);

        if (SymbolEqualityComparer.Default.Equals(declaringType, this._resource))
        {
            return SymbolEqualityComparer.Default.Equals(getter.ContainingType, this._resource)
                || getter.DeclaredAccessibility switch
                {
                    Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal => true,
                    Accessibility.Internal or Accessibility.ProtectedAndInternal => inResourceAssembly,
                    _ => false,
                };
        }

        return getter.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal or Accessibility.Public
            && inResourceAssembly;
    }

    private static bool IsNeverWritten(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != JsonIgnoreAttributeName)
            {
                continue;
            }

            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == "Condition" && argument.Value.Value is int condition)
                {
                    return condition == JsonIgnoreAlways;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// A property, at any depth below a resource, that is a deferred sequence which may hold a resource.
    /// </summary>
    /// <param name="Path">The property's path from the resource, its names joined with dots (<c>Address.Lines</c>).</param>
    /// <param name="TypeName">The property's declared type, as the consumer would write it.</param>
    /// <param name="Location">Where the resource's own property on the path is declared, or <see langword="null"/> when it
    /// is not in source.</param>
    internal sealed record DeferredSequence(string Path, string TypeName, Location? Location);

    /// <summary>
    /// Writes <paramref name="name"/> as an identifier: with an <c>@</c> when it is a keyword (<c>@event</c>), which a
    /// symbol's name leaves out.
    /// </summary>
    /// <param name="name">A symbol's name.</param>
    /// <returns>The identifier.</returns>
    internal static string Escape(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;
    }
}
