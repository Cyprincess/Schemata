using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Cel.Tests;

[Trait("Layer", "Unit")]
public class CelCompileVisitorShould
{
    private static readonly MethodInfo ShoutMethod = typeof(CelCompileVisitorShould)
        .GetMethod(nameof(Shout), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly CelCompiler _compiler = new();

    [Theory]
    [InlineData("4294967296 == big_amount")]
    [InlineData("big_amount == 4294967296")]
    public void Compile_EqualityBeyondIntRange_IsOrderIndependent(string source) {
        var func = _compiler.Compile<NumbersRow, bool>(_compiler.Parse(source)).Compile();

        Assert.True(func(new() { BigAmount = 4294967296L }));
        Assert.False(func(new() { BigAmount = 7L }));
    }

    [Theory]
    [InlineData("2147483648 + amount", 2147483649L)]
    [InlineData("amount + 2147483648", 2147483649L)]
    public void Compile_IntAndLongArithmetic_PromotesToLong(string source, long expected) {
        var func = _compiler.Compile<NumbersRow, long>(_compiler.Parse(source)).Compile();

        Assert.Equal(expected, func(new() { Amount = 1 }));
    }

    [Fact]
    public void Compile_UIntAndIntOperands_PromoteToLong() {
        var func = _compiler.Compile<NumbersRow, long>(_compiler.Parse("quantity + amount")).Compile();

        Assert.Equal(4294967298L, func(new() { Quantity = 4294967295U, Amount = 3 }));
    }

    [Theory]
    [InlineData("quantity + amount")]
    [InlineData("amount + quantity")]
    public void Mixed_Integral_Arithmetic_Preserves_Promotion_In_Object_And_Boolean_Results(string source) {
        var row = new NumbersRow { Quantity = uint.MaxValue, Amount = -3 };
        var value = _compiler.Compile<NumbersRow, object>(_compiler.Parse(source)).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(_compiler.Parse($"({source}) > 0 || false")).Compile();

        Assert.Equal(4294967292L, Assert.IsType<long>(value(row)));
        Assert.True(predicate(row));
        Assert.False(predicate(new() { Quantity = 1, Amount = -3 }));
    }

    [Theory]
    [InlineData("people.exists(p, has(p.full_name) && 10 / p.amount > 2)", true)]
    [InlineData("people.all(p, has(p.full_name) && 10 / p.amount < 2)", false)]
    public void Macro_Uses_Typed_Members_And_Masks_An_Error_With_A_Later_Result(string source, bool dominant) {
        var tree = _compiler.Parse(source);
        var result = _compiler.Compile<Group, object>(tree).Compile();
        var predicate = _compiler.Compile<Group, bool>(tree).Compile();
        var failing = new Person("Alice", 0);
        var absent = new Person(null, 0);
        var dominantPerson = new Person("Bob", 2);

        Assert.Equal(dominant, result(new([failing, dominantPerson])));
        Assert.Equal(dominant, predicate(new([failing, dominantPerson])));
        Assert.Equal(new CelError("divide by zero"), result(new([failing])));
        Assert.False(predicate(new([failing])));
        Assert.Equal(false, result(new([absent])));
    }

    [Theory]
    [InlineData("people.exists(p, true)")]
    [InlineData("people.all(p, true)")]
    [InlineData("people.exists(p, 10 / p.amount > 2)")]
    [InlineData("people.all(p, 10 / p.amount < 2)")]
    [InlineData("people.filter(p, true).size() > 0")]
    [InlineData("people.map(p, p).size() > 0")]
    public void Null_Macro_Source_Is_A_Maskable_Error(string macro) {
        var row = new Group(null);
        var dominant = _compiler.Parse($"{macro} || 10 / 1 > 0");
        var undominated = _compiler.Parse($"{macro} || false");

        Assert.Equal(true, _compiler.Compile<Group, object>(dominant).Compile()(row));
        Assert.True(_compiler.Compile<Group, bool>(dominant).Compile()(row));
        Assert.Equal(new CelError("no matching overload"), _compiler.Compile<Group, object>(undominated).Compile()(row));
        Assert.False(_compiler.Compile<Group, bool>(undominated).Compile()(row));
    }

    [Theory]
    [InlineData("people.exists(p, 10 / p.amount > 2)", true)]
    [InlineData("people.all(p, 10 / p.amount < 2)", false)]
    public void Null_Macro_Element_Receiver_Allows_A_Later_Result_To_Mask_The_Error(string source, bool dominant) {
        var tree = _compiler.Parse(source);
        var result = _compiler.Compile<Group, object>(tree).Compile();
        var predicate = _compiler.Compile<Group, bool>(tree).Compile();

        Assert.Equal(dominant, result(new([null, new("Bob", 2)])));
        Assert.Equal(dominant, predicate(new([null, new("Bob", 2)])));
        Assert.Equal(new CelError("no such field"), result(new([null])));
        Assert.False(predicate(new([null])));
        Assert.Equal(true, _compiler.Compile<Group, object>(_compiler.Parse($"{source} || true")).Compile()(new([null])));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("ready")]
    public void Null_Boolean_Operand_Cannot_Mask_Division_Error_Or_Be_Negated(string operand) {
        var row = new NumbersRow { BigAmount = 10 };
        var undominated = _compiler.Parse($"!({operand} && big_amount / 0 > 0)");
        var dominant = _compiler.Parse($"!({operand} && false)");

        Assert.False(_compiler.Compile<NumbersRow, bool>(_compiler.Parse(operand)).Compile()(row));
        Assert.IsType<CelError>(_compiler.Compile<NumbersRow, object>(undominated).Compile()(row));
        Assert.False(_compiler.Compile<NumbersRow, bool>(undominated).Compile()(row));
        Assert.Equal(true, _compiler.Compile<NumbersRow, object>(dominant).Compile()(row));
        Assert.True(_compiler.Compile<NumbersRow, bool>(dominant).Compile()(row));
    }

    [Theory]
    [InlineData("quantity in [amount, -1]")]
    [InlineData("quantity in [amount]")]
    [InlineData("[amount].contains(quantity)")]
    public void Mixed_List_Membership_Uses_Cel_Numeric_Equality(string membership) {
        var tree = _compiler.Parse($"{membership} || big_amount / 0 > 0");
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();

        Assert.Equal(true, result(new() { Quantity = 1, Amount = 1 }));
        Assert.True(predicate(new() { Quantity = 1, Amount = 1 }));
        Assert.Equal(new CelError("divide by zero"), result(new() { Quantity = 1, Amount = -1 }));
        Assert.False(predicate(new() { Quantity = 1, Amount = -1 }));
    }

    [Theory]
    [InlineData("[1] in [[1]]", true)]
    [InlineData("[1] in [[2]]", false)]
    [InlineData("b'a' in [b'a']", true)]
    [InlineData("b'a' in [b'b']", false)]
    [InlineData("allowed in [[amount]]", true)]
    [InlineData("allowed in [[big_amount]]", false)]
    [InlineData("{amount: 'x'} in [{big_amount - 1: 'x'}]", true)]
    [InlineData("{amount: 'x'} in [{amount: 'y'}]", false)]
    [InlineData("(0.0 / 0.0) in [0.0 / 0.0]", false)]
    [InlineData("measurement in measurements", false)]
    public void List_Membership_Uses_Structural_Cel_Equality(string source, bool expected) {
        var tree = _compiler.Parse(source);
        var row = new NumbersRow {
            Amount = 1, BigAmount = 2, Allowed = [1],
            Measurement = double.NaN, Measurements = [double.NaN, null],
        };

        Assert.Equal(expected, _compiler.Compile<NumbersRow, object>(tree).Compile()(row));
        Assert.Equal(expected, _compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
    }

    [Theory]
    [InlineData("(amount > 0 ? [amount] : []).exists(x, x + amount > 0)")]
    [InlineData("(amount <= 0 ? [] : [amount]).exists(x, x + amount > 0)")]
    public void Conditional_List_Macro_Retains_Checked_Element_Type(string source) {
        var evaluate = _compiler.Compile<NumbersRow, object>(_compiler.Parse(source)).Compile();

        Assert.Equal(true, evaluate(new() { Amount = 1 }));
        Assert.Equal(false, evaluate(new() { Amount = -1 }));
        Assert.Equal(new CelError("overflow"), evaluate(new() { Amount = int.MaxValue }));
    }

    [Theory]
    [InlineData("(amount > 0 ? [amount] : [big_amount, big_amount]).size() == 1", true, false)]
    [InlineData("(amount > 0 ? [amount] : [big_amount, big_amount]).exists(x, x == 1)", true, false)]
    [InlineData("(amount > 0 ? [amount] : [big_amount, big_amount]).all(x, x == 2)", false, true)]
    public void Mixed_Width_Conditional_Lists_Can_Be_Consumed(string source, bool positive, bool negative) {
        var evaluate = _compiler.Compile<NumbersRow, bool>(_compiler.Parse(source)).Compile();

        Assert.Equal(positive, evaluate(new() { Amount = 1, BigAmount = 2 }));
        Assert.Equal(negative, evaluate(new() { Amount = -1, BigAmount = 2 }));
    }

    [Theory]
    [InlineData("[[amount]].exists(xs, xs.exists(x, x + amount > 0))")]
    [InlineData("[[amount]].filter(xs, true).exists(xs, xs.exists(x, x + amount > 0))")]
    [InlineData("(ready ? [[amount]] : []).exists(xs, xs.exists(x, x + amount > 0))")]
    public void Nested_List_Macros_Preserve_Checked_Width_And_Error_Masking(string source) {
        var tree = _compiler.Parse(source);
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();
        var masked = _compiler.Compile<NumbersRow, object>(_compiler.Parse($"{source} || amount > 0")).Compile();
        var overflow = new NumbersRow { Amount = int.MaxValue, Ready = true };

        Assert.Equal(new CelError("overflow"), result(overflow));
        Assert.False(predicate(overflow));
        Assert.Equal(true, masked(overflow));
        Assert.Equal(true, result(new() { Amount = 1, Ready = true }));
        Assert.Equal(false, result(new() { Amount = -1, Ready = true }));
    }

    [Theory]
    [InlineData("amount in (ready ? [amount] : [])")]
    [InlineData("[[amount], [big_amount]].exists(xs, 1 in xs)")]
    [InlineData("[allowed, [big_amount]].exists(xs, 1 in xs)")]
    [InlineData("[[amount].map(x, x + 1), [big_amount + 1]].exists(xs, 2 in xs)")]
    public void Nested_And_Conditional_Lists_Are_Usable_As_Values(string source) {
        var evaluate = _compiler.Compile<NumbersRow, object>(_compiler.Parse(source)).Compile();

        Assert.Equal(true, evaluate(new() { Amount = 1, BigAmount = 2, Allowed = [1], Ready = true }));
        Assert.Equal(false, evaluate(new() { Amount = 2, BigAmount = 3, Allowed = [2], Ready = false }));
    }

    [Fact]
    public void Boxed_Byte_Strings_Do_Not_Become_Lists() {
        var tree = _compiler.Parse("[allowed, b'a'].exists(xs, 97 in xs)");
        var evaluate = _compiler.Compile<NumbersRow, object>(tree).Compile();

        Assert.Equal(new CelError("no matching overload"), evaluate(new() { Allowed = [1] }));
        Assert.Equal(true, evaluate(new() { Allowed = [97] }));
    }

    [Theory]
    [InlineData("amount in prices")]
    [InlineData("[amount, big_amount].exists(x, x in prices)")]
    public void List_Membership_Matches_Integral_Values_To_Exact_Decimals(string source) {
        var predicate = _compiler.Compile<NumbersRow, bool>(_compiler.Parse(source)).Compile();

        Assert.True(predicate(new() { Amount = 1, BigAmount = 2, Prices = [1m] }));
        Assert.False(predicate(new() { Amount = 1, BigAmount = 2, Prices = [1.25m] }));
    }

    [Theory]
    [InlineData("labels == {big_amount: 'x'}", true)]
    [InlineData("{big_amount: 'x'} == labels", true)]
    [InlineData("labels == {big_amount: 'y'}", false)]
    [InlineData("{big_amount: 'y'} == labels", false)]
    [InlineData("duplicate_labels == {1: 'x', 2: 'x'}", false)]
    [InlineData("{1: 'x', 2: 'x'} == duplicate_labels", false)]
    public void Map_Equality_Matches_Distinct_Cel_Keys_In_Both_Directions(string source, bool expected) {
        var evaluate = _compiler.Compile<NumbersRow, object>(_compiler.Parse(source)).Compile();
        var row = new NumbersRow {
            BigAmount = 1,
            Labels = new() { [1] = "x" },
            DuplicateLabels = new() { [1] = "x", [1L] = "x" },
        };

        Assert.Equal(expected, evaluate(row));
    }

    [Theory]
    [InlineData("left_items == right_items")]
    [InlineData("left_items in [right_items]")]
    [InlineData("left_labels == right_labels")]
    [InlineData("left_labels in [right_labels]")]
    public void Recursive_Collections_Compare_Their_Remaining_Values(string source) {
        var evaluate = _compiler.Compile<RecursiveRow, bool>(_compiler.Parse(source)).Compile();
        var row = new RecursiveRow();
        row.LeftItems.Add(row.LeftItems);
        row.LeftLabels["cycle"] = row.LeftLabels;
        row.LeftItems.Add(7L);
        row.LeftLabels["value"] = 7L;

        Assert.True(evaluate(row with { RightItems = row.LeftItems, RightLabels = row.LeftLabels }));

        row.RightItems.Add(row.RightItems);
        row.RightItems.Add(7L);
        row.RightLabels["cycle"] = row.RightLabels;
        row.RightLabels["value"] = 7L;
        Assert.True(evaluate(row));

        row.RightItems[1] = 8L;
        row.RightLabels["value"] = 8L;
        Assert.False(evaluate(row));

        object nan = double.NaN;
        row.LeftItems[1] = nan;
        row.LeftLabels["value"] = nan;
        Assert.False(evaluate(row with { RightItems = row.LeftItems, RightLabels = row.LeftLabels }));
    }

    [Theory]
    [InlineData("full_name in {'a': 1}", "no such key")]
    [InlineData("'a' in {full_name: 1}", "invalid_argument")]
    public void Null_Map_Key_Is_An_Error_That_Logical_Operands_Can_Mask(string membership, string message) {
        var absent = new Profile();
        var present = new Profile { FullName = "a" };
        var tree = _compiler.Parse(membership);
        var result = _compiler.Compile<Profile, object>(tree).Compile();
        var predicate = _compiler.Compile<Profile, bool>(tree).Compile();
        var dominant = _compiler.Parse($"{membership} || 1 / 1 == 1");

        Assert.Equal(new CelError(message), result(absent));
        Assert.False(predicate(absent));
        Assert.Equal(true, result(present));
        Assert.Equal(true, _compiler.Compile<Profile, object>(dominant).Compile()(absent));
        Assert.True(_compiler.Compile<Profile, bool>(dominant).Compile()(absent));
    }

    [Theory]
    [InlineData("[amount]", 1, true)]
    [InlineData("[0, amount]", 1, true)]
    [InlineData("[0, amount]", 0, false)]
    public void Macro_Divisor_Promotes_And_Allows_A_Later_Nonzero_Element(string list, int amount, bool matches) {
        var tree = _compiler.Parse($"{list}.exists(x, big_amount / x > 0)");
        var row = new NumbersRow { BigAmount = 2, Amount = amount };
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile()(row);

        Assert.Equal<object>(matches ? true : new CelError("divide by zero"), result);
        Assert.Equal(matches, _compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
    }

    [Theory]
    [InlineData("null in [amount]")]
    [InlineData("'1' in [amount]")]
    public void Homogeneous_Numeric_List_Rejects_A_Nonmatching_Type(string source) {
        var tree = _compiler.Parse(source);
        var row = new NumbersRow { Amount = 1 };

        Assert.Equal(false, _compiler.Compile<NumbersRow, object>(tree).Compile()(row));
        Assert.False(_compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
    }

    [Fact]
    public void Macro_Preserves_Decimal_Arithmetic_And_Division_Errors() {
        var tree = _compiler.Parse("[denominator].exists(x, price / x == price)");
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();

        Assert.Equal(true, result(new() { Price = 1.25m, Denominator = 1m }));
        Assert.True(predicate(new() { Price = 1.25m, Denominator = 1m }));
        Assert.Equal(false, result(new() { Price = 1.25m, Denominator = 2m }));
        Assert.False(predicate(new() { Price = 1.25m, Denominator = 2m }));
        Assert.Equal(new CelError("divide by zero"), result(new() { Price = 1.25m }));
        Assert.False(predicate(new() { Price = 1.25m }));
    }

    [Fact]
    public void Macro_Preserves_Checked_Int_Width_Until_An_Operand_Dominates() {
        const string macro = "[amount].exists(x, amount + x > 0)";
        var tree = _compiler.Parse(macro);
        var masked = _compiler.Parse($"({macro}) || true");
        var row = new NumbersRow { Amount = int.MaxValue };

        Assert.Equal(new CelError("overflow"), _compiler.Compile<NumbersRow, object>(tree).Compile()(row));
        Assert.False(_compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
        Assert.Equal(true, _compiler.Compile<NumbersRow, object>(masked).Compile()(row));
        Assert.True(_compiler.Compile<NumbersRow, bool>(masked).Compile()(row));
    }

    [Theory]
    [InlineData("[amount]")]
    [InlineData("[amount, big_amount]")]
    public void Macro_Arithmetic_Matches_Typed_List_Values(string list) {
        var tree = _compiler.Parse($"{list}.exists(x, (amount + x) in allowed)");
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();

        Assert.Equal(true, result(new() { Amount = 1, BigAmount = 1, Allowed = [2] }));
        Assert.True(predicate(new() { Amount = 1, BigAmount = 1, Allowed = [2] }));
        Assert.Equal(false, result(new() { Amount = 1, BigAmount = 1, Allowed = [3] }));
        Assert.False(predicate(new() { Amount = 1, BigAmount = 1, Allowed = [3] }));
    }

    [Theory]
    [InlineData("[amount]")]
    [InlineData("[amount, big_amount]")]
    public void Macro_Arithmetic_Matches_Map_Literal_Keys(string list) {
        var tree = _compiler.Parse($"{list}.exists(x, (amount / x) in {{amount: true}})");
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();

        Assert.Equal(true, result(new() { Amount = 1, BigAmount = 1 }));
        Assert.True(predicate(new() { Amount = 1, BigAmount = 1 }));
        Assert.Equal(false, result(new() { Amount = 2, BigAmount = 2 }));
        Assert.False(predicate(new() { Amount = 2, BigAmount = 2 }));
    }

    [Fact]
    public void Equivalent_Map_Keys_Produce_A_Maskable_Error() {
        const string membership = "2 in {amount: true, big_amount: false}";
        var tree = _compiler.Parse(membership);
        var masked = _compiler.Parse($"({membership}) || true");
        var row = new NumbersRow { Amount = 1, BigAmount = 1 };
        var result = _compiler.Compile<NumbersRow, object>(tree).Compile();
        var predicate = _compiler.Compile<NumbersRow, bool>(tree).Compile();

        Assert.IsType<CelError>(result(row));
        Assert.False(predicate(row));
        Assert.Equal(true, _compiler.Compile<NumbersRow, object>(masked).Compile()(row));
        Assert.True(predicate(new() { Amount = 1, BigAmount = 2 }));
    }

    [Theory]
    [InlineData("true || big_amount / 0 > 0", true)]
    [InlineData("big_amount / 0 > 0 || true", true)]
    [InlineData("false && big_amount + 1 > 0", false)]
    [InlineData("big_amount + 1 > 0 && false", false)]
    public void Dominating_Boolean_Masks_Typed_Arithmetic_Errors(string source, bool expected) {
        var tree = _compiler.Parse(source);
        var row = new NumbersRow { BigAmount = long.MaxValue };

        Assert.Equal(expected, Assert.IsType<bool>(_compiler.Compile<NumbersRow, object>(tree).Compile()(row)));
        Assert.Equal(expected, _compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
    }

    [Theory]
    [InlineData("big_amount / 0 > 0 || false", "divide by zero")]
    [InlineData("true && big_amount + 1 > 0", "overflow")]
    [InlineData("big_amount % 0 == 0", "modulus by zero")]
    [InlineData("!(big_amount / 0 == null)", "divide by zero")]
    [InlineData("big_amount / 0 > 0 ? true : false", "divide by zero")]
    public void Undominated_Arithmetic_Error_Reaches_The_Result_Boundary(string source, string message) {
        var tree = _compiler.Parse(source);
        var row = new NumbersRow { BigAmount = long.MaxValue };

        Assert.Equal(new CelError(message), _compiler.Compile<NumbersRow, object>(tree).Compile()(row));
        Assert.False(_compiler.Compile<NumbersRow, bool>(tree).Compile()(row));
    }

    [Theory]
    [InlineData("full_name.contains('A') || (size(full_name) > 0 && false)", null, "no matching overload")]
    [InlineData("full_name.matches('[') || (size(full_name) > 0 && false)", "Alice", null)]
    public void Typed_String_Operation_Errors_Survive_A_Non_Dominating_Operand(
        string source, string? name, string? expectedMessage
    ) {
        var tree = _compiler.Parse(source);
        var row = new Profile { FullName = name };
        var result = Assert.IsType<CelError>(_compiler.Compile<Profile, object>(tree).Compile()(row));

        if (expectedMessage is not null) {
            Assert.Equal(expectedMessage, result.Message);
        }

        Assert.False(_compiler.Compile<Profile, bool>(tree).Compile()(row));
    }

    [Theory]
    [InlineData("full_name.contains('A')", null)]
    [InlineData("full_name.matches('[')", "Alice")]
    [InlineData("full_name.size() > 0", null)]
    public void Typed_String_Operation_Errors_Can_Be_Masked_By_The_Right_Operand(string left, string? name) {
        var tree = _compiler.Parse($"{left} || true");
        var row = new Profile { FullName = name };

        Assert.Equal(true, _compiler.Compile<Profile, object>(tree).Compile()(row));
        Assert.True(_compiler.Compile<Profile, bool>(tree).Compile()(row));
    }

    [Fact]
    public void Compile_UIntAndULongOperands_PromoteToULong() {
        var func = _compiler.Compile<NumbersRow, ulong>(_compiler.Parse("quantity + total")).Compile();

        Assert.Equal(3UL, func(new() { Quantity = 1U, Total = 2UL }));
    }

    [Theory]
    [InlineData("total + big_amount")]
    [InlineData("big_amount + total")]
    public void Compile_ULongAndLongOperands_RejectLackOfCommonRepresentation(string source) {
        var tree = _compiler.Parse(source);

        Assert.Throws<ExpressionException>(() => _compiler.Compile<NumbersRow, ulong>(tree));
    }

    [Theory]
    [InlineData("small + other_small", 60000)]
    [InlineData("other_small + small", 60000)]
    [InlineData("octet + other_octet", 400)]
    [InlineData("other_octet + octet", 400)]
    [InlineData("small + octet", 30200)]
    [InlineData("octet + small", 30200)]
    public void Compile_SmallIntegralArithmetic_PromotesWithoutOverflow(string source, int expected) {
        var func = _compiler.Compile<NumbersRow, int>(_compiler.Parse(source)).Compile();

        Assert.Equal(expected, func(new() { Small = 30000, OtherSmall = 30000, Octet = 200, OtherOctet = 200 }));
    }

    [Fact]
    public void Compile_CustomFunction_BindsInValueMode() {
        var options = new ExpressionCompileOptions {
            Functions = { ["shout"] = new(args => Expression.Call(ShoutMethod, args[0])) },
        };
        var func = _compiler.Compile<object, object>(_compiler.Parse("shout(name)"), options).Compile();

        Assert.Equal("ALICE", func(new Dictionary<string, object?> { ["name"] = "alice" }));
    }

    [Fact]
    public void Compile_ContextAlias_BindsBareIdentifierToContextInValueMode() {
        var options = new ExpressionCompileOptions { ContextAlias = "s" };
        var func    = _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("s"), options)
                                .Compile();
        var row = new Dictionary<string, object?> { ["name"] = "alice" };

        Assert.Same(row, func(row));
    }

    [Fact]
    public void Compile_ContextAlias_ResolvesQualifiedMembersInValueMode() {
        var options = new ExpressionCompileOptions { ContextAlias = "s" };
        var func    = _compiler
                     .Compile<IReadOnlyDictionary<string, object?>, bool>(_compiler.Parse("s.name == 'alice'"), options)
                     .Compile();

        Assert.True(func(new Dictionary<string, object?> { ["name"] = "alice" }));
        Assert.False(func(new Dictionary<string, object?> { ["name"] = "bob" }));
    }

    [Fact]
    public void Compile_ContextAlias_ResolvesQualifiedMembersInTypedMode() {
        var options = new ExpressionCompileOptions { ContextAlias = "s" };
        var func    = _compiler.Compile<Profile, bool>(_compiler.Parse("s.full_name == 'Alice'"), options).Compile();

        Assert.True(func(new() { FullName = "Alice" }));
        Assert.False(func(new() { FullName = "Bob" }));
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void Compile_FilteredMapWithBareIdentifierPredicate_FiltersThroughPredicateField(bool enabled, int expected) {
        var func = _compiler
                  .Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("items.map(x, enabled, x)"))
                  .Compile();
        var items = new object?[] {
            new Dictionary<string, object?> { ["v"] = 1L },
            new Dictionary<string, object?> { ["v"] = 2L },
        };

        var result = Assert.IsType<List<object?>>(func(new Dictionary<string, object?> {
            ["enabled"] = enabled,
            ["items"]   = items,
        }));

        Assert.Equal(expected, result.Count);
    }

    [Theory]
    [InlineData("amount == null", false)]
    [InlineData("amount != null", true)]
    [InlineData("null == null", true)]
    public void Compile_NullComparison_AgainstNonNullableValue_DecidesStatically(string source, bool expected) {
        var func = _compiler.Compile<NumbersRow, bool>(_compiler.Parse(source)).Compile();

        Assert.Equal(expected, func(new() { Amount = 7 }));
    }

    [Theory]
    [InlineData("full_name < 'Bob'", true, false)]
    [InlineData("full_name <= 'Alice'", true, false)]
    [InlineData("full_name > 'Aaron'", true, true)]
    [InlineData("full_name >= 'Bob'", false, true)]
    public void Compile_TypedStringRelation_ComparesCodePoints(string source, bool aliceExpected, bool bobExpected) {
        var func = _compiler.Compile<Profile, bool>(_compiler.Parse(source)).Compile();
        Assert.Equal(aliceExpected, func(new() { FullName = "Alice" }));
        Assert.Equal(bobExpected, func(new() { FullName = "Bob" }));
    }

    [Theory]
    [InlineData("amount < null")]
    [InlineData("null >= amount")]
    [InlineData("null < null")]
    public void Compile_OrderingAgainstNull_RejectsAtCompileTime(string source) {
        var tree = _compiler.Parse(source);

        Assert.Throws<ExpressionException>(() => _compiler.Compile<NumbersRow, bool>(tree));
    }

    [Fact]
    public void Compile_NullComparison_AgainstNullableValue_KeepsNullSemantics() {
        var func = _compiler.Compile<NullableRow, bool>(_compiler.Parse("amount == null")).Compile();

        Assert.True(func(new() { Amount = null }));
        Assert.False(func(new() { Amount = 7 }));
    }

    [Theory]
    [InlineData("'a' + 'b'")]
    [InlineData("first + second")]
    public void Compile_StringAddition_ConcatsInTypedMode(string source) {
        var func = _compiler.Compile<TextRow, string>(_compiler.Parse(source)).Compile();

        Assert.Equal("ab", func(new() { First = "a", Second = "b" }));
    }

    [Fact]
    public void Compile_NullComparison_TypedMode_MatchesValueMode() {
        var typed  = _compiler.Compile<NumbersRow, bool>(_compiler.Parse("amount == null")).Compile();
        var valued = _compiler
                    .Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("amount == null"))
                    .Compile();
        var row = new Dictionary<string, object?> { ["amount"] = 1L };

        Assert.False(typed(new() { Amount = 1 }));
        Assert.Equal(false, valued(row));
    }

    [Fact]
    public void Compile_StringAddition_TypedMode_MatchesValueMode() {
        var typed  = _compiler.Compile<TextRow, string>(_compiler.Parse("first + second")).Compile();
        var valued = _compiler
                    .Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("first + second"))
                    .Compile();
        var row = new Dictionary<string, object?> { ["first"] = "a", ["second"] = "b" };

        Assert.Equal("ab", typed(new() { First = "a", Second = "b" }));
        Assert.Equal("ab", valued(row));
    }

    [Fact]
    public void Compile_InOperator_ResolvesContainsKeyThroughExplicitInterface() {
        var func = _compiler.Compile<LabelRow, bool>(_compiler.Parse("'a' in labels")).Compile();

        Assert.True(func(new() { Labels = new(["a", "b"]) }));
        Assert.False(func(new() { Labels = new(["b"]) }));
    }

    [Theory]
    [InlineData("big_amount + 1", long.MaxValue)]
    [InlineData("big_amount - 1", long.MinValue)]
    [InlineData("big_amount * 2", long.MaxValue)]
    public void Compile_Int64CheckedArithmeticAtBoundary_RaisesOverflow(string source, long value) {
        var func = _compiler.Compile<NumbersRow, long>(_compiler.Parse(source)).Compile();

        Assert.Throws<OverflowException>(() => func(new() { BigAmount = value }));
    }

    [Theory]
    [InlineData("total + 1u", ulong.MaxValue)]
    [InlineData("total - 1u", 0UL)]
    [InlineData("total * 2u", ulong.MaxValue)]
    public void Compile_UInt64CheckedArithmeticAtBoundary_RaisesOverflow(string source, ulong value) {
        var func = _compiler.Compile<NumbersRow, ulong>(_compiler.Parse(source)).Compile();

        Assert.Throws<OverflowException>(() => func(new() { Total = value }));
    }

    [Theory]
    [InlineData("size(full_name)")]
    [InlineData("full_name.size()")]
    public void Size_Counts_Combining_And_Supplementary_Code_Points(string source) {
        var tree = _compiler.Parse(source);
        const string text = "\U0001F600e\u0301";
        Assert.Equal(3, _compiler.Compile<Profile, int>(tree).Compile()(new() { FullName = text }));
        Assert.Equal(3L, _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(tree).Compile()(
            new Dictionary<string, object?> { ["full_name"] = text }));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    public void Ordering_Uses_CodePoints_In_Typed_And_Dictionary_Contexts(string culture) {
        var tree = _compiler.Parse("first < second");
        var typed = _compiler.Compile<TextRow, bool>(tree).Compile();
        var valued = _compiler.Compile<IReadOnlyDictionary<string, object?>, bool>(tree).Compile();
        var previous = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.True(typed(new() { First = "\uE000", Second = "\U00010000" }));
            Assert.False(typed(new() { First = "\U00010000", Second = "\uE000" }));
            Assert.True(valued(new Dictionary<string, object?> { ["first"] = "\uE000", ["second"] = "\U00010000" }));
            Assert.False(valued(new Dictionary<string, object?> { ["first"] = "\U00010000", ["second"] = "\uE000" }));
        } finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("-big_amount", long.MinValue)]
    [InlineData("big_amount + 1", long.MaxValue)]
    [InlineData("big_amount / -1", long.MinValue)]
    public void Arithmetic_Reports_Overflow_In_Typed_And_Dictionary_Contexts(string source, long value) {
        var tree = _compiler.Parse(source);
        var row = new NumbersRow { BigAmount = value };
        var dictionary = new Dictionary<string, object?> { ["big_amount"] = value };
        Assert.Equal(new CelError("overflow"), _compiler.Compile<NumbersRow, object>(tree).Compile()(row));
        Assert.Equal(new CelError("overflow"),
            _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(tree).Compile()(dictionary));
    }

    [Fact]
    public void Arithmetic_Reports_Unsigned_Overflow_In_Typed_And_Dictionary_Contexts() {
        var tree = _compiler.Parse("total + 1u");
        Assert.Equal(new CelError("overflow"),
            _compiler.Compile<NumbersRow, object>(tree).Compile()(new() { Total = ulong.MaxValue }));
        Assert.Equal(new CelError("overflow"),
            _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(tree).Compile()(
                new Dictionary<string, object?> { ["total"] = ulong.MaxValue }));
    }

    [Theory]
    [InlineData("-(big_amount) < 0", false)]
    [InlineData("big_amount / 0 > 0", false)]
    [InlineData("big_amount / 0 > 0 || true", true)]
    [InlineData("!(big_amount / 0 > 0)", false)]
    public void Arithmetic_Errors_Respect_Cel_Predicate_Logic(string source, bool expected) {
        var tree = _compiler.Parse(source);
        Assert.Equal(expected, _compiler.Compile<NumbersRow, bool>(tree).Compile()(new() { BigAmount = long.MinValue }));
        Assert.Equal(expected, _compiler.Compile<IReadOnlyDictionary<string, object?>, bool>(tree).Compile()(
            new Dictionary<string, object?> { ["big_amount"] = long.MinValue }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(7, 7u, true)]
    [InlineData(-1, uint.MaxValue, false)]
    [InlineData(0.75f, 0.75d, true)]
    [InlineData(0.1f, 0.1d, false)]
    public void Boxed_Scalar_Equality_Preserves_Mixed_Width_Numeric_Comparisons(object left, object right, bool equal) {
        var row = new BoxedOperands(left, right);
        var equality = _compiler.Compile<BoxedOperands, bool>(_compiler.Parse("left == right")).Compile();
        var inequality = _compiler.Compile<BoxedOperands, bool>(_compiler.Parse("left != right")).Compile();

        Assert.Equal(equal, equality(row));
        Assert.Equal(!equal, inequality(row));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("==")]
    [InlineData("!=")]
    public void Boxed_Equality_Propagates_The_First_Error_Unless_Masked(string op) {
        var row = new BoxedOperands(new CelError("left operand"), new CelError("right operand"));
        var result = _compiler.Compile<BoxedOperands, object>(_compiler.Parse($"left {op} right")).Compile();
        var masked = _compiler.Compile<BoxedOperands, bool>(_compiler.Parse($"left {op} right || true")).Compile();

        Assert.Equal(new CelError("left operand"), result(row));
        Assert.True(masked(row));
    }

    private sealed record BoxedOperands(object Left, object Right);

    [Fact]
    public void Compile_ArrayEquality_ComparesDistinctInstancesByContent() {
        var equal    = _compiler.Compile<StructuralRow, bool>(_compiler.Parse("left_numbers == right_numbers")).Compile();
        var notEqual = _compiler.Compile<StructuralRow, bool>(_compiler.Parse("left_numbers != right_numbers")).Compile();
        var row = new StructuralRow { LeftNumbers = [1, 2], RightNumbers = [1, 2] };

        Assert.NotSame(row.LeftNumbers, row.RightNumbers);
        Assert.True(equal(row));
        Assert.False(notEqual(row));

        row.RightNumbers = [1, 3];
        Assert.False(equal(row));
        Assert.True(notEqual(row));
    }

    [Fact]
    public void Compile_MapEquality_ComparesEntriesRegardlessOfOrder() {
        var equal    = _compiler.Compile<StructuralRow, bool>(_compiler.Parse("left_labels == right_labels")).Compile();
        var notEqual = _compiler.Compile<StructuralRow, bool>(_compiler.Parse("left_labels != right_labels")).Compile();
        var row = new StructuralRow {
            LeftLabels  = new() { ["first"] = "1", ["second"] = "2" },
            RightLabels = new() { ["second"] = "2", ["first"] = "1" },
        };

        Assert.NotSame(row.LeftLabels, row.RightLabels);
        Assert.True(equal(row));
        Assert.False(notEqual(row));

        row.RightLabels["second"] = "3";
        Assert.False(equal(row));
        Assert.True(notEqual(row));
    }

    [Fact]
    public void Equality_ReadOnly_Maps_Ignore_Entry_Order_But_Compare_Nested_List_Order() {
        var tree = _compiler.Parse("left_labels == right_labels");
        var typed = _compiler.Compile<ReadOnlyMapRow, bool>(tree).Compile();
        var dynamic = _compiler.Compile<IReadOnlyDictionary<string, object?>, bool>(tree).Compile();
        var left = new ReadOnlyMap<long[]>(new() { ["a"] = [1L, 2L], ["b"] = [3L] });
        var equal = new ReadOnlyMap<long[]>(new() { ["b"] = [3L], ["a"] = [1L, 2L] });
        var different = new ReadOnlyMap<long[]>(new() { ["b"] = [3L], ["a"] = [2L, 1L] });

        Assert.True(typed(new(left, equal)));
        Assert.False(typed(new(left, different)));
        Assert.True(dynamic(new Dictionary<string, object?> { ["left_labels"] = left, ["right_labels"] = equal }));
        Assert.False(dynamic(new Dictionary<string, object?> { ["left_labels"] = left, ["right_labels"] = different }));
    }

    private sealed record ReadOnlyMapRow(IReadOnlyDictionary<string, long[]> LeftLabels, IReadOnlyDictionary<string, long[]> RightLabels);

    private sealed class ReadOnlyMap<T>(Dictionary<string, T> entries) : IReadOnlyDictionary<string, T>
    {
        public int Count => entries.Count;
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<T> Values => entries.Values;
        public T this[string key] => entries[key];
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value) =>
            entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData("amount + '1'")]
    [InlineData("amount == '1'")]
    [InlineData("amount < '1'")]
    [InlineData("'a' - 'b'")]
    public void Compile_InvalidBinaryOperatorShapes_SurfaceExpressionException(string source) {
        var tree = _compiler.Parse(source);

        Assert.Throws<ExpressionException>(() => _compiler.Compile<NumbersRow, object>(tree));
    }

    private static string? Shout(object? value) {
        return value is string text ? text.ToUpperInvariant() : null;
    }

    #region Nested type: NumbersRow

    private sealed class NumbersRow
    {
        public int Amount { get; set; }

        public int[] Allowed { get; set; } = [];

        public decimal Price { get; set; }

        public decimal Denominator { get; set; }

        public decimal[] Prices { get; set; } = [];

        public double? Measurement { get; set; }

        public double?[] Measurements { get; set; } = [];

        public Dictionary<int, string> Labels { get; set; } = new();

        public Dictionary<object, string> DuplicateLabels { get; set; } = new();

        public bool? Ready { get; set; }

        public uint Quantity { get; set; }

        public long BigAmount { get; set; }

        public ulong Total { get; set; }

        public short Small { get; set; }

        public short OtherSmall { get; set; }

        public byte Octet { get; set; }

        public byte OtherOctet { get; set; }
    }

    #endregion

    private sealed record Person(string? FullName, int Amount);

    private sealed record Group(Person?[]? People);

    #region Nested type: Profile

    private sealed class Profile
    {
        public string? FullName { get; set; }
    }

    #endregion

    #region Nested type: LabelRow

    private sealed class LabelRow
    {
        public LabelMap Labels { get; set; } = new([]);
    }

    #endregion

    #region Nested type: TextRow

    private sealed class TextRow
    {
        public string First { get; set; } = string.Empty;

        public string Second { get; set; } = string.Empty;
    }

    #endregion

    #region Nested type: StructuralRow

    private sealed class StructuralRow
    {
        public long[] LeftNumbers { get; set; } = [];

        public long[] RightNumbers { get; set; } = [];

        public Dictionary<string, string> LeftLabels { get; set; } = new();

        public Dictionary<string, string> RightLabels { get; set; } = new();
    }

    #endregion

    private sealed record RecursiveRow
    {
        public List<object?> LeftItems { get; init; } = [];

        public List<object?> RightItems { get; init; } = [];

        public Dictionary<string, object?> LeftLabels { get; init; } = [];

        public Dictionary<string, object?> RightLabels { get; init; } = [];
    }

    #region Nested type: NullableRow

    private sealed class NullableRow
    {
        public int? Amount { get; set; }
    }

    #endregion

    #region Nested type: LabelMap

    private sealed class LabelMap(string[] keys) : IReadOnlyDictionary<string, object?>
    {
        private readonly IReadOnlyDictionary<string, object?> _map = keys.ToDictionary(key => key, key => (object?)key);

        bool IReadOnlyDictionary<string, object?>.ContainsKey(string key) {
            return _map.ContainsKey(key);
        }

        bool IReadOnlyDictionary<string, object?>.TryGetValue(string key, out object? value) {
            return _map.TryGetValue(key, out value);
        }

        IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => _map.Keys;

        IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => _map.Values;

        int IReadOnlyCollection<KeyValuePair<string, object?>>.Count => _map.Count;

        object? IReadOnlyDictionary<string, object?>.this[string key] => _map[key];

        IEnumerator<KeyValuePair<string, object?>> IEnumerable<KeyValuePair<string, object?>>.GetEnumerator() {
            return _map.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() {
            return _map.GetEnumerator();
        }
    }

    #endregion
}
