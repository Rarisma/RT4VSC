using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace UnoLsp.Metadata;

/// <summary>
/// Reads a compiled assembly's public surface (types, properties, events, attached properties,
/// enum values, and - when a sibling &lt;assembly&gt;.xml doc file exists - doc-comment summaries)
/// using System.Reflection.Metadata (a metadata-only reader over the PE/CLI file format).
/// This deliberately never uses System.Reflection/Assembly.Load: we never execute or JIT
/// anything from the target assembly, and never need it to be loadable into the current
/// process (different TFM, different architecture, etc. all still work).
/// </summary>
public static class AssemblyExtractor
{
    public static IEnumerable<XamlTypeInfo> Extract(string assemblyPath) => Extract(assemblyPath, null);

    /// <summary>
    /// <see cref="Extract(string)"/>, additionally appending every assembly-level
    /// <c>[XmlnsDefinition("uri", "Clr.Namespace")]</c> the assembly declares to
    /// <paramref name="xmlnsDefinitions"/> (when non-null). Avalonia maps its whole control library
    /// onto <c>https://github.com/avaloniaui</c> this way, and third-party libraries add their own
    /// namespaces to the same URI, so the attribute - not a hard-coded namespace list - is what says
    /// which types the default xmlns makes visible.
    /// </summary>
    public static IEnumerable<XamlTypeInfo> Extract(string assemblyPath, ICollection<XmlnsDefinition>? xmlnsDefinitions)
    {
        try
        {
            return ExtractCore(assemblyPath, xmlnsDefinitions);
        }
        catch
        {
            // Missing file, corrupt PE header, corrupt metadata tables, truncated file, etc. -
            // never throw out of here. The caller is walking a whole compile closure and one bad
            // dll shouldn't take the rest down.
            return Array.Empty<XamlTypeInfo>();
        }
    }

    private static IEnumerable<XamlTypeInfo> ExtractCore(string assemblyPath, ICollection<XmlnsDefinition>? xmlnsDefinitions)
    {
        var results = new List<XamlTypeInfo>();

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
            return results;

        var reader = peReader.GetMetadataReader();
        var provider = new FullNameTypeProvider();
        var attributeProvider = new AttributeTypeProvider(provider);
        var docSummaries = LoadDocSummaries(assemblyPath);

        if (xmlnsDefinitions is not null)
            ReadXmlnsDefinitions(reader, provider, attributeProvider, xmlnsDefinitions);

        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var typeDef = reader.GetTypeDefinition(typeHandle);

            // XAML never instantiates a nested type by its nested name, so skip these entirely
            // (this also naturally excludes the "<Module>" pseudo-type isn't nested, but its
            // visibility below already filters it out).
            if (!typeDef.GetDeclaringType().IsNil)
                continue;

            // Public (top-level) types only.
            if ((typeDef.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                continue;

            var name = reader.GetString(typeDef.Name);
            var ns = reader.GetString(typeDef.Namespace);

            // Generic type definitions (List`1 etc.) aren't XAML-instantiable by a bare tag name,
            // but they ARE bases: Avalonia's <On>/<OnPlatform> inherit every member they have from
            // OnExtensionBase`2-style generic classes. So they are recorded - under their
            // backtick name, which no tag can ever spell, and flagged abstract so nothing offers
            // them as elements - purely so a derived type's member walk can pass through them.
            var isGenericDefinition = name.Contains('`');

            var baseTypeFullName = ResolveBaseTypeFullName(reader, provider, typeDef.BaseType);
            var isEnum = baseTypeFullName == "System.Enum";
            var isAbstract = isGenericDefinition || (typeDef.Attributes & TypeAttributes.Abstract) != 0;

            var info = new XamlTypeInfo
            {
                Name = name,
                ClrNamespace = ns,
                BaseTypeFullName = baseTypeFullName,
                IsAbstract = isAbstract,
                IsEnum = isEnum,
                ContentProperty = ReadContentProperty(reader, provider, attributeProvider, typeDef),
            };

            if (docSummaries is not null && docSummaries.TryGetValue("T:" + info.FullName, out var typeSummary))
                info.DocSummary = typeSummary;

            if (isEnum)
            {
                foreach (var fieldHandle in typeDef.GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    var fieldName = reader.GetString(field.Name);
                    if (fieldName == "value__")
                        continue; // the special backing-field for the underlying integral value
                    info.EnumValues.Add(fieldName);
                }

                results.Add(info);
                continue;
            }

            PopulateMembers(reader, provider, attributeProvider, typeDef, info, docSummaries);

            results.Add(info);
        }

        return results;
    }

    private static void PopulateMembers(
        MetadataReader reader,
        FullNameTypeProvider provider,
        AttributeTypeProvider attributeProvider,
        TypeDefinition typeDef,
        XamlTypeInfo info,
        IReadOnlyDictionary<string, string>? docSummaries)
    {
        var instancePropertyNames = new HashSet<string>();
        var staticPropertyNamedX = new HashSet<string>(); // "XProperty" static properties -> X

        foreach (var propHandle in typeDef.GetProperties())
        {
            var propDef = reader.GetPropertyDefinition(propHandle);
            var accessors = propDef.GetAccessors();
            var getter = ResolveMethod(reader, accessors.Getter);
            var setter = ResolveMethod(reader, accessors.Setter);

            if (!IsPublicAccessor(getter) && !IsPublicAccessor(setter))
                continue;

            var isStatic = IsStaticAccessor(getter) || IsStaticAccessor(setter);
            var propName = reader.GetString(propDef.Name);

            if (isStatic)
            {
                if (propName.Length > "Property".Length && propName.EndsWith("Property", StringComparison.Ordinal))
                    staticPropertyNamedX.Add(propName[..^"Property".Length]);
                continue; // static properties are never regular declared members
            }

            instancePropertyNames.Add(propName);

            // Avalonia marks the content property on the PROPERTY ([Content] from
            // Avalonia.Metadata) rather than naming it in a class-level [ContentProperty]. A
            // class-level declaration, when present, has already been read and wins.
            if (info.ContentProperty is null && HasContentAttribute(reader, provider, propDef))
                info.ContentProperty = propName;

            var typeFullName = propDef.DecodeSignature(provider, null).ReturnType;
            var member = new XamlMemberInfo
            {
                Name = propName,
                TypeFullName = typeFullName,
                IsEvent = false,
                IsAttached = false,
            };

            if (docSummaries is not null && docSummaries.TryGetValue($"P:{info.FullName}.{propName}", out var propSummary))
                member.DocSummary = propSummary;

            info.Members.Add(member);
        }

        foreach (var eventHandle in typeDef.GetEvents())
        {
            var eventDef = reader.GetEventDefinition(eventHandle);
            var accessors = eventDef.GetAccessors();
            var adder = ResolveMethod(reader, accessors.Adder);
            var remover = ResolveMethod(reader, accessors.Remover);

            if (!IsPublicAccessor(adder) && !IsPublicAccessor(remover))
                continue;

            var eventName = reader.GetString(eventDef.Name);
            var eventTypeFullName = ResolveHandleFullName(reader, provider, eventDef.Type) ?? "System.Object";

            var member = new XamlMemberInfo
            {
                Name = eventName,
                TypeFullName = eventTypeFullName,
                IsEvent = true,
                IsAttached = false,
            };

            if (docSummaries is not null && docSummaries.TryGetValue($"E:{info.FullName}.{eventName}", out var eventSummary))
                member.DocSummary = eventSummary;

            info.Members.Add(member);
        }

        // Attached-property detection: GetX(1 param)+SetX(2 params), or a static "XProperty"
        // field/property, and X must not also be a declared instance property.
        var getMethodByX = new Dictionary<string, MethodDefinitionHandle>();
        var setXNames = new HashSet<string>();

        foreach (var methodHandle in typeDef.GetMethods())
        {
            var methodDef = reader.GetMethodDefinition(methodHandle);
            if (!IsPublicMethod(methodDef) || (methodDef.Attributes & MethodAttributes.Static) == 0)
                continue;

            var methodName = reader.GetString(methodDef.Name);
            var isGet = methodName.StartsWith("Get", StringComparison.Ordinal);
            var isSet = !isGet && methodName.StartsWith("Set", StringComparison.Ordinal);
            if ((!isGet && !isSet) || methodName.Length <= 3)
                continue;

            MethodSignature<string> signature;
            try
            {
                signature = methodDef.DecodeSignature(provider, null);
            }
            catch
            {
                continue; // exotic/unresolvable signature - just don't count this method as a candidate
            }

            var x = methodName[3..];
            if (isGet && signature.ParameterTypes.Length == 1)
                getMethodByX[x] = methodHandle;
            else if (isSet && signature.ParameterTypes.Length == 2)
                setXNames.Add(x);
        }

        // X -> the value type carried by a generic "XProperty" field's type argument (Avalonia's
        // AttachedProperty<T>/StyledProperty<T>), for an attached property with no GetX accessor
        // to read the type from.
        var fieldValueTypeByX = new Dictionary<string, string>();

        foreach (var fieldHandle in typeDef.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            if ((field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public ||
                (field.Attributes & FieldAttributes.Static) == 0)
                continue;

            var fieldName = reader.GetString(field.Name);
            if (fieldName.Length > "Property".Length && fieldName.EndsWith("Property", StringComparison.Ordinal))
            {
                var x = fieldName[..^"Property".Length];
                staticPropertyNamedX.Add(x);

                try
                {
                    if (PropertyValueTypeProvider.ValueTypeOf(field) is { Length: > 0 } valueType)
                        fieldValueTypeByX[x] = valueType;
                }
                catch
                {
                    // exotic field signature - the attached property just keeps System.Object
                }
            }
        }

        var attachedNames = new HashSet<string>(staticPropertyNamedX);
        foreach (var x in getMethodByX.Keys)
        {
            if (setXNames.Contains(x))
                attachedNames.Add(x);
        }

        // An instance property with a static GetX/SetX pair beside it is ALSO attached. It keeps
        // its single instance entry, flagged (see XamlMemberInfo.IsAlsoAttached).
        for (int i = 0; i < info.Members.Count; i++)
        {
            var existing = info.Members[i];
            if (!existing.IsEvent && getMethodByX.ContainsKey(existing.Name) && setXNames.Contains(existing.Name))
            {
                info.Members[i] = new XamlMemberInfo
                {
                    Name = existing.Name,
                    TypeFullName = existing.TypeFullName,
                    IsAlsoAttached = true,
                    DocSummary = existing.DocSummary,
                };
            }
        }

        attachedNames.ExceptWith(instancePropertyNames);

        foreach (var x in attachedNames)
        {
            var typeFullName = "System.Object";
            if (getMethodByX.TryGetValue(x, out var getHandle))
            {
                try
                {
                    typeFullName = reader.GetMethodDefinition(getHandle).DecodeSignature(provider, null).ReturnType;
                }
                catch
                {
                    typeFullName = "System.Object";
                }
            }
            else if (fieldValueTypeByX.TryGetValue(x, out var fieldValueType))
            {
                typeFullName = fieldValueType;
            }

            info.Members.Add(new XamlMemberInfo
            {
                Name = x,
                TypeFullName = typeFullName,
                IsEvent = false,
                IsAttached = true,
            });
        }
    }

    /// <summary>Reads the XAML content property name declared on <paramref name="typeDef"/> via a
    /// [ContentProperty] custom attribute, or null. Two attribute shapes are accepted, matched by
    /// the attribute type's simple name ending in "ContentPropertyAttribute" (so the
    /// Microsoft.UI.Xaml.Markup, Windows.UI.Xaml.Markup and Uno declarations all qualify without
    /// hard-coding a namespace list):
    /// <list type="bullet">
    /// <item>WinUI/Uno: parameterless ctor + NAMED argument "Name" (a field on Uno, a property on
    /// the WinUI projection - both are just named arguments in the blob): [ContentProperty(Name = "Children")]</item>
    /// <item>WPF-style fallback: a single FIXED string ctor argument: [ContentProperty("Children")]</item>
    /// </list>
    /// Never throws: a malformed blob, an unresolvable ctor, an argument type this reader can't
    /// decode, etc. all leave the result null for this type and extraction carries on.</summary>
    private static string? ReadContentProperty(
        MetadataReader reader,
        FullNameTypeProvider provider,
        AttributeTypeProvider attributeProvider,
        TypeDefinition typeDef)
    {
        try
        {
            foreach (var attrHandle in typeDef.GetCustomAttributes())
            {
                try
                {
                    var attr = reader.GetCustomAttribute(attrHandle);
                    var attrTypeName = ResolveAttributeTypeFullName(reader, provider, attr);
                    if (attrTypeName is null || !attrTypeName.EndsWith("ContentPropertyAttribute", StringComparison.Ordinal))
                        continue;

                    var value = attr.DecodeValue(attributeProvider);

                    foreach (var named in value.NamedArguments)
                    {
                        if (named.Name == "Name" && named.Value is string namedValue && namedValue.Length > 0)
                            return namedValue;
                    }

                    if (value.FixedArguments.Length == 1 && value.FixedArguments[0].Value is string fixedValue && fixedValue.Length > 0)
                        return fixedValue;
                }
                catch
                {
                    // This one attribute is unreadable (corrupt blob, exotic argument shape, ...);
                    // keep looking at the type's other attributes rather than giving up on the type.
                }
            }
        }
        catch
        {
            // Corrupt custom-attribute table for this type - same answer as "no attribute".
        }

        return null;
    }

    /// <summary>Whether <paramref name="propDef"/> carries Avalonia's <c>[Content]</c> attribute
    /// (<c>Avalonia.Metadata.ContentAttribute</c>, matched by the simple name "ContentAttribute" so a
    /// re-declaration in another namespace still counts). Never throws.</summary>
    private static bool HasContentAttribute(MetadataReader reader, FullNameTypeProvider provider, PropertyDefinition propDef)
    {
        try
        {
            foreach (var attrHandle in propDef.GetCustomAttributes())
            {
                var attr = reader.GetCustomAttribute(attrHandle);
                var attrTypeName = ResolveAttributeTypeFullName(reader, provider, attr);
                if (attrTypeName is not null &&
                    (attrTypeName == "ContentAttribute" || attrTypeName.EndsWith(".ContentAttribute", StringComparison.Ordinal)))
                    return true;
            }
        }
        catch
        {
            // corrupt attribute table - same as "no attribute"
        }

        return false;
    }

    /// <summary>Appends the assembly's <c>[XmlnsDefinition(uri, clrNamespace)]</c> attributes
    /// (WPF, WinUI and Avalonia all spell it this way: two positional strings) to
    /// <paramref name="into"/>. Matched by the attribute type's simple name, like
    /// [ContentProperty]. Never throws: an unreadable attribute is skipped.</summary>
    private static void ReadXmlnsDefinitions(
        MetadataReader reader,
        FullNameTypeProvider provider,
        AttributeTypeProvider attributeProvider,
        ICollection<XmlnsDefinition> into)
    {
        try
        {
            foreach (var attrHandle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                try
                {
                    var attr = reader.GetCustomAttribute(attrHandle);
                    var attrTypeName = ResolveAttributeTypeFullName(reader, provider, attr);
                    if (attrTypeName is null || !attrTypeName.EndsWith("XmlnsDefinitionAttribute", StringComparison.Ordinal))
                        continue;

                    var value = attr.DecodeValue(attributeProvider);
                    if (value.FixedArguments.Length >= 2 &&
                        value.FixedArguments[0].Value is string { Length: > 0 } uri &&
                        value.FixedArguments[1].Value is string { Length: > 0 } clrNamespace)
                    {
                        into.Add(new XmlnsDefinition(uri, clrNamespace));
                    }
                }
                catch
                {
                    // this one attribute is unreadable - keep going
                }
            }
        }
        catch
        {
            // no assembly definition / corrupt table - contributes nothing
        }
    }

    /// <summary>Full name of the type that declares a custom attribute's constructor. The ctor is
    /// a MethodDefinition when the attribute type lives in the same assembly (Uno.UI.dll's own
    /// ContentPropertyAttribute on Uno.UI.dll's own types), or a MemberReference whose parent is a
    /// TypeReference when it comes from another assembly (an app dll referencing Uno.UI). Anything
    /// else (a generic attribute's TypeSpecification parent etc.) resolves through the same
    /// provider used for member signatures, which renders those as "System.Object" - i.e. they
    /// never match the name test and are ignored.</summary>
    private static string? ResolveAttributeTypeFullName(MetadataReader reader, FullNameTypeProvider provider, CustomAttribute attr)
    {
        switch (attr.Constructor.Kind)
        {
            case HandleKind.MethodDefinition:
                var methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                return GetTypeDefFullName(reader, methodDef.GetDeclaringType());

            case HandleKind.MemberReference:
                var memberRef = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                return ResolveHandleFullName(reader, provider, memberRef.Parent);

            default:
                return null;
        }
    }

    /// <summary>A type's base as a full name. Unlike <see cref="ResolveHandleFullName"/>, a closed
    /// generic base (<c>OnPlatformExtensionBase&lt;object, On&gt;</c>, a TypeSpecification) resolves
    /// to its OPEN definition's name ("...OnPlatformExtensionBase`2") - the name that definition is
    /// recorded under - instead of collapsing to System.Object and cutting the inheritance chain.</summary>
    private static string? ResolveBaseTypeFullName(MetadataReader reader, FullNameTypeProvider provider, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.TypeSpecification)
        {
            try
            {
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (blob.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance)
                {
                    blob.ReadSignatureTypeCode(); // CLASS / VALUETYPE
                    var definition = blob.ReadTypeHandle();
                    if (!definition.IsNil)
                        return ResolveHandleFullName(reader, provider, definition);
                }
            }
            catch
            {
                // fall through to the generic rendering
            }
        }

        return ResolveHandleFullName(reader, provider, handle);
    }

    private static MethodDefinition? ResolveMethod(MetadataReader reader, MethodDefinitionHandle handle) =>
        handle.IsNil ? null : reader.GetMethodDefinition(handle);

    private static bool IsPublicMethod(MethodDefinition method) =>
        (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;

    private static bool IsPublicAccessor(MethodDefinition? method) =>
        method is { } m && IsPublicMethod(m);

    private static bool IsStaticAccessor(MethodDefinition? method) =>
        method is { } m && (m.Attributes & MethodAttributes.Static) != 0;

    /// <summary>Resolves a type handle (as found on a BaseType or an event's Type) to a full
    /// name string. TypeDefinition handles are resolved within the same assembly; TypeReference
    /// handles are resolved by namespace+name only (no resolution-scope/assembly chasing - we
    /// never load the referenced assembly). TypeSpecification handles (used for e.g. a closed
    /// generic base/event type) fall back through the same provider used for member signatures,
    /// which renders "System.Object" for anything it can't express as a plain name.</summary>
    private static string? ResolveHandleFullName(MetadataReader reader, FullNameTypeProvider provider, EntityHandle handle)
    {
        if (handle.IsNil)
            return null;

        return handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeDefFullName(reader, (TypeDefinitionHandle)handle),
            HandleKind.TypeReference => GetTypeRefFullName(reader, (TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => provider.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
            _ => null,
        };
    }

    private static string GetTypeDefFullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var typeDef = reader.GetTypeDefinition(handle);
        var name = reader.GetString(typeDef.Name);
        var ns = reader.GetString(typeDef.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    private static string GetTypeRefFullName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var typeRef = reader.GetTypeReference(handle);
        var name = reader.GetString(typeRef.Name);
        var ns = reader.GetString(typeRef.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    /// <summary>Loads &lt;assembly&gt;.xml next to the dll (the standard C# XML doc-comment
    /// output) if present, into a name -> summary-text dictionary keyed by the doc-comment id
    /// string ("T:Full.Name", "P:Full.Name.Prop", "E:Full.Name.Event"). Returns null (not an
    /// empty dictionary) when the file doesn't exist, purely so callers can skip the lookup
    /// entirely; either way, a missing file is never an error.</summary>
    private static Dictionary<string, string>? LoadDocSummaries(string assemblyPath)
    {
        var xmlPath = Path.ChangeExtension(assemblyPath, ".xml");
        if (!File.Exists(xmlPath))
            return null;

        try
        {
            var doc = XDocument.Load(xmlPath);
            var result = new Dictionary<string, string>();

            foreach (var member in doc.Descendants("member"))
            {
                var nameAttribute = member.Attribute("name");
                if (nameAttribute is null)
                    continue;

                var summaryElement = member.Element("summary");
                if (summaryElement is null)
                    continue;

                var text = summaryElement.Value.Trim();
                if (text.Length > 0)
                    result[nameAttribute.Value] = text;
            }

            return result;
        }
        catch
        {
            return null; // malformed doc xml - treat exactly like "no doc file"
        }
    }

    /// <summary>
    /// A minimal <see cref="ISignatureTypeProvider{TType,TGenericContext}"/> that renders a type
    /// as its CLR full name ("System.String", "Fixture.Controls.UIElement", ...) for the shapes
    /// XAML actually cares about: primitives, and plain class/valuetype references (both
    /// TypeDefinition, for same-assembly types, and TypeReference, for cross-assembly types -
    /// namespace+name only, no resolution-scope chasing/assembly loading).
    ///
    /// Everything else a signature can express - arrays, pointers, byref, generic instantiations
    /// and type parameters, function pointers, modified types - has no single meaningful "full
    /// name" for XAML's purposes, so it falls back to "System.Object" (or, for the
    /// pass-through-only shapes below, its element type) rather than attempting a deeper
    /// (and much more complex) generic-signature renderer.
    /// </summary>
    private sealed class FullNameTypeProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Boolean => "System.Boolean",
            PrimitiveTypeCode.Byte => "System.Byte",
            PrimitiveTypeCode.SByte => "System.SByte",
            PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.Int32 => "System.Int32",
            PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt16 => "System.UInt16",
            PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.UInt64 => "System.UInt64",
            PrimitiveTypeCode.IntPtr => "System.IntPtr",
            PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
            PrimitiveTypeCode.Object => "System.Object",
            PrimitiveTypeCode.String => "System.String",
            PrimitiveTypeCode.Void => "System.Void",
            PrimitiveTypeCode.TypedReference => "System.TypedReference",
            _ => "System.Object",
        };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetTypeDefFullName(reader, handle);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            GetTypeRefFullName(reader, handle);

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        // Exotic shapes: no attempt at a "real" name, just a safe, non-throwing fallback.
        public string GetSZArrayType(string elementType) => "System.Object";
        public string GetArrayType(string elementType, ArrayShape shape) => "System.Object";
        public string GetPointerType(string elementType) => "System.Object";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => "System.Object";
        public string GetGenericMethodParameter(object? genericContext, int index) => "System.Object";
        public string GetGenericTypeParameter(object? genericContext, int index) => "System.Object";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "System.Object";

        // Pass-through modifiers that don't change "what type is this" for our purposes.
        public string GetByReferenceType(string elementType) => elementType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    }

    /// <summary>
    /// Decodes a static "XProperty" field's signature to the VALUE type its property object carries:
    /// for a generic instantiation (Avalonia's <c>AttachedProperty&lt;bool&gt;</c>,
    /// <c>StyledProperty&lt;double&gt;</c>) that is the last type argument, rendered as a full name.
    /// A non-generic field (WinUI's plain <c>DependencyProperty</c>) carries no value type, which
    /// this reports as null so the caller keeps its own fallback.
    /// </summary>
    private sealed class PropertyValueTypeProvider : ISignatureTypeProvider<string, object?>
    {
        public static readonly PropertyValueTypeProvider Instance = new();
        private static readonly FullNameTypeProvider Names = new();

        // Marks a name that came out of a generic instantiation's type argument, so the
        // top-level caller can tell "AttachedProperty<bool>" (-> System.Boolean) apart from a
        // plain non-generic field type (-> no value type at all).
        private const char GenericMarker = '\u0001';

        /// <summary>The value type, or null when the field's type is not a generic instantiation.</summary>
        public static string? ValueTypeOf(FieldDefinition field)
        {
            var decoded = field.DecodeSignature(Instance, null);
            return decoded.Length > 1 && decoded[0] == GenericMarker ? decoded[1..] : null;
        }

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            if (typeArguments.Length == 0)
                return "System.Object";

            var last = typeArguments[^1];

            // T? is just T for XAML's purposes (no marker: Nullable is not the property object).
            if (genericType == "System.Nullable`1")
                return last;

            // A nested non-nullable generic argument (AttachedProperty<IList<T>>) has no single
            // useful name; only the outermost instantiation's own argument counts.
            return GenericMarker + (last.Length > 0 && last[0] == GenericMarker ? "System.Object" : last);
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => Names.GetPrimitiveType(typeCode);
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            Names.GetTypeFromDefinition(reader, handle, rawTypeKind);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            Names.GetTypeFromReference(reader, handle, rawTypeKind);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        // A nested generic argument (AttachedProperty<IList<T>>) or any exotic shape: no single name.
        public string GetSZArrayType(string elementType) => "System.Object";
        public string GetArrayType(string elementType, ArrayShape shape) => "System.Object";
        public string GetPointerType(string elementType) => "System.Object";
        public string GetGenericMethodParameter(object? genericContext, int index) => "System.Object";
        public string GetGenericTypeParameter(object? genericContext, int index) => "System.Object";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "System.Object";
        public string GetByReferenceType(string elementType) => elementType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    }

    /// <summary>
    /// The <see cref="ICustomAttributeTypeProvider{TType}"/> counterpart of
    /// <see cref="FullNameTypeProvider"/>, used only to decode [ContentProperty] blobs. It needs to
    /// understand exactly what such a blob can contain - a string (named or positional) - and
    /// merely not fall over on anything else: primitives and type refs/defs render as full names
    /// (delegated to <see cref="FullNameTypeProvider"/>), System.Type arguments and arrays get
    /// placeholder names, and enum arguments are refused outright. The refusal is deliberate:
    /// decoding an enum needs its underlying width, which would mean resolving the enum's
    /// defining assembly; guessing Int32 instead could mis-align the blob and hand back garbage
    /// for a string that follows. No real ContentPropertyAttribute carries an enum, and the
    /// caller's catch turns the refusal into "null for this type", which is the answer we want.
    /// </summary>
    private sealed class AttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        private readonly FullNameTypeProvider _names;

        public AttributeTypeProvider(FullNameTypeProvider names) => _names = names;

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => _names.GetPrimitiveType(typeCode);

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            _names.GetTypeFromDefinition(reader, handle, rawTypeKind);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            _names.GetTypeFromReference(reader, handle, rawTypeKind);

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetSystemType() => "System.Type";

        public bool IsSystemType(string type) => type == "System.Type";

        // A typeof(...) argument is stored as an assembly-qualified name string; we only need a
        // token to carry it through, never to resolve it.
        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) =>
            throw new NotSupportedException("Enum-typed custom attribute arguments are not decoded (see AttributeTypeProvider).");
    }
}
