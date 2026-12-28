using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace PortwayApi.Helpers;

/// <summary>
/// Filter error with a message that is safe to return to the client
/// </summary>
internal sealed class ODataFilterException(string message) : NotSupportedException(message);

internal static class ODataLikeGuard
{
    internal const int MaxListValues = 2000;
    private const int MaxExpressionDepth = 800;
    private static readonly EdmModel EmptyModel = new();

    public static void Check(string? filter, Func<string, bool>? isTextColumn = null)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return;

        var token = new UriQueryExpressionParser(EmptyModel, MaxExpressionDepth).ParseFilter(filter);
        CheckComparisons(token);
        if (CheckValues(token, isTextColumn ?? (_ => false)) > MaxListValues)
            throw new ODataFilterException($"The in lists in $filter have a combined maximum of {MaxListValues} values.");
    }

    private static int CheckValues(QueryToken? token, Func<string, bool> isTextColumn)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (token)
        {
            case InToken { Right: CollectionLiteralToken list }:
                return list.Items.Count;
            case UnaryOperatorToken unary:
                if (unary.OperatorKind == UnaryOperatorKind.Negate)
                    CheckOperand(unary.Operand, isTextColumn);
                return CheckValues(unary.Operand, isTextColumn);
            case FunctionCallToken call:
                return call.Arguments.Sum(argument => CheckValues(argument.ValueToken, isTextColumn));
            case BinaryOperatorToken binary:
                if (binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Modulo)
                {
                    CheckOperand(binary.Left, isTextColumn);
                    CheckOperand(binary.Right, isTextColumn);
                }
                if (binary is { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Modulo, Right: LiteralToken { Value: IConvertible divisor and not string } }
                    && divisor.ToDouble(CultureInfo.InvariantCulture) == 0)
                    throw new ODataFilterException("$filter contains a division by zero.");
                return CheckValues(binary.Left, isTextColumn) + CheckValues(binary.Right, isTextColumn);
            default:
                return 0;
        }
    }

    private static void CheckOperand(QueryToken operand, Func<string, bool> isTextColumn)
    {
        if (operand is LiteralToken { Value: string } || (operand is EndPathToken { NextToken: null } column && isTextColumn(column.Identifier)))
            throw new ODataFilterException("$filter contains a calculation on a text value.");
    }

    private static void CheckComparisons(QueryToken? token)
    {
        switch (token)
        {
            case UnaryOperatorToken unary:
                CheckComparisons(unary.Operand);
                break;
            case BinaryOperatorToken { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } logical:
                CheckComparisons(logical.Left);
                CheckComparisons(logical.Right);
                break;
            case BinaryOperatorToken { Left: FunctionCallToken call } comparison:
                CheckFunction(call, comparison.OperatorKind, comparison.Right as LiteralToken);
                break;
            case BinaryOperatorToken { Right: FunctionCallToken call } mirrored:
                var kind = mirrored.OperatorKind == BinaryOperatorKind.LessThanOrEqual ? BinaryOperatorKind.GreaterThanOrEqual
                    : mirrored.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual ? BinaryOperatorKind.LessThanOrEqual
                    : mirrored.OperatorKind;
                CheckFunction(call, kind, mirrored.Left as LiteralToken);
                break;
        }
    }

    private static void CheckFunction(FunctionCallToken call, BinaryOperatorKind kind, LiteralToken? literal)
    {
        var supported = call.Name.ToLowerInvariant() switch
        {
            "tolower" or "toupper" => kind == BinaryOperatorKind.Equal,
            "indexof" => (kind, literal?.Value) is (BinaryOperatorKind.Equal, -1) or (BinaryOperatorKind.GreaterThanOrEqual, 0),
            _ => true
        };
        if (!supported)
            throw new NotSupportedException($"Function '{call.Name}' does not support operator '{kind}' with this value in $filter");
    }
}
