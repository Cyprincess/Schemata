# Expressions

Field property values and `Object` field assignments accept literals, calls and references.
They are parsed but not evaluated. Enum assignments have a separate, literal-only parser rule
and must pass the integer check in [Enums](enums.md).

```text
expression = literal | function call | reference
```

The parser tries literal first, then function call (a qualified name followed by `(`), then
reference.

## Literals

Strings come in four forms; the triple-quoted forms are tried before the standard quoted forms.
Standard quoting delegates to Parlot's `Terms.String()` and numbers to `Terms.Decimal()`.

```text
'single-quoted'
"double-quoted"
'''triple single-quoted
multi-line'''
"""triple double-quoted
multi-line"""

42      3.14      0.5
true    false     null
```

`true`, `false`, and `null` are matched case-insensitively.

## Function calls

A function call is a qualified name, `(`, zero or more comma-separated argument expressions, and
`)`. Arguments may be any expression form, including nested calls.

```text
= now()
= obfuscate(email_address)
= format(first_name, last_name)
= coalesce(display_name, full_name)
```

## References

A reference is a dot-separated qualified name that is neither a literal nor followed by `(`.

```text
= category.id
= Status.Draft
= parent.name
```

## Where each form is accepted

| Context                | Accepted forms |
| ---------------------- | -------------- |
| Field property value   | All            |
| `Object` ViewField `=` | All            |
| Enum value assignment  | Literal only   |

Enum value assignments use the `Literal` sub-parser, so a function call or reference after `=` in
an enum value is a parse error.

## See also

- [Grammar](grammar.md)
- [Fields](fields.md)
- [Objects](objects.md)
