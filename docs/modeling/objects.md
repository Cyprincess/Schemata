# Objects

An `Object` block records projection syntax on an entity's parsed `View` node. The generator
emits no projection types, infers no field types, and evaluates no assignments. Define request,
detail or summary DTOs in C#; see [Resource overview](../documents/resource/overview.md).

## Syntax

```text
Object <name> {
    [Note ...]
    [ViewFields...]
}
```

The keyword is `Object` (case-insensitive).

## ViewField forms

A view field takes one of three forms. In an object body, the parser accepts a non-nullable
type and field name as a pair only if `[`, `{` or `=` follows in a valid document. Otherwise
each identifier can begin a separate untyped field.

**Untyped:** The AST stores the name without an explicit type:

```text
id
full_name
create_time
```

**Nullable typed:** The type ends in `?` and is followed by a field name:

```text
string? display_name
timestamp? deleted_at
```

**Typed:** The type and name are followed by `[`, `{`, or `=`:

```text
string title [omit]
int age { Note 'years' }
string label = format(first_name, last_name)
```

## Options

The parser recognizes `[omit]` and `[omit all]`. Both are metadata; neither changes the emitted
entity or implements projection behavior.

## Nested and computed fields

ViewFields nest inside `{ }`, and a field may carry an `= expression` assignment.

```text
Object response {
    User.response author [omit all] {
        id
        nickname
    }
    title
    obfuscated_email = obfuscate(email_address)
    category_id      = category.id
}
```

## See also

- [Expressions](expressions.md) — forms accepted in a ViewField assignment
- [Grammar](grammar.md) — view and view-field production rules
