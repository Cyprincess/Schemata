# Grammar

The [SKM grammar](../ebnf-modeling.txt) describes the document parser in
`generators/Schemata.Modeling.Generator/Parser.cs`. The parser reads an optional initial
`Namespace`, then top-level `Entity`, `Trait`, and `Enum` declarations, and requires end of input.

## Declarations and composition

An entity can contain fields, notes, `Use` declarations, enums, nested traits, `Object` blocks,
and `Index` declarations. A trait body accepts only fields, notes, and `Use` declarations. Nested
traits are parsed but do not take part in resolution or emission.

A colon base list and a `Use` declaration use the same type-name grammar. It includes qualified
names and closed generic arguments, including nested generics, nullable types, and arrays.
Field type names are narrower: a qualified name with an optional `?`.

## Object fields

In an `Object` body, `?` marks the preceding qualified name as a type. For a non-nullable typed
field, the parser looks past the second identifier for `[`, `{`, or `=`. Without that continuation,
adjacent identifiers are treated as separate fields in a valid document. The standalone field
sub-parser also accepts a bare type/name pair; it is not the grammar used inside an `Object` body.

## Tokens and literals

Keywords ignore case; declaration and identifier spelling is preserved. The document parser skips
whitespace, `//` line comments, and `/* … */` block comments. Option entries ignore case, spaces,
and underscores, so `not null`, `NotNull`, and `not_null` are equivalent. An unknown option is a
syntax error.

Expression positions try literals, function calls, then references. The parser tries triple-quoted
strings before standard quoted strings. Enum assignments parse a literal and the generator then
requires an `Int32` decimal integer. See [Diagnostics](overview.md#diagnostics) for the distinction
between parser and generator errors.

## See also

- [Entities](entities.md)
- [Fields](fields.md)
- [Objects](objects.md)
- [Expressions](expressions.md)
