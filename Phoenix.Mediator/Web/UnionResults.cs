#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Http;
using Phoenix.Mediator.Wrappers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Phoenix.Mediator.Web;

/// <summary>
/// C# unions as results: <c>union PlaceOrderResult(OrderDto, ErrorResponse)</c> is answered, and documented, as the case
/// it holds.
/// </summary>
internal static class UnionResults
{
    /// <summary>
    /// The case a union holds, or <paramref name="value"/> itself when it isn't a union. A union case can be a union too.
    /// </summary>
    public static object? GetHeldValue(object? value)
    {
        while (value is IUnion union and not IResult)
            value = union.Value;

        return value;
    }

    /// <summary>
    /// The case types of a union that a <c>200</c> can carry: all but the ones that bring their own status, an
    /// <see cref="ErrorResponse"/> or an <see cref="IResult"/>. <see langword="false"/> when the type isn't a union, when
    /// it has no such case to leave out, or when it has no other.
    /// </summary>
    public static bool TryLeaveOutCasesWithTheirOwnStatus(Type type, [NotNullWhen(true)] out Type[]? successTypes)
    {
        successTypes = null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (!IsUnion(type))
            return false;

        var types = new HashSet<Type>();
        AddWithCases(type, types);

        var cases = types.Where(static t => !IsUnion(t)).ToArray();
        var remaining = cases.Where(static t => !HasItsOwnStatus(t)).ToArray();
        if (remaining.Length == 0 || remaining.Length == cases.Length)
            return false;

        successTypes = remaining;
        return true;
    }

    private static void AddWithCases(Type type, HashSet<Type> types)
    {
        if (!types.Add(type) || !IsUnion(type))
            return;

        // The case types of a union are the parameter types of its public one-parameter constructors.
        foreach (var constructor in type.GetConstructors())
        {
            if (constructor.GetParameters() is [var parameter])
                AddWithCases(parameter.ParameterType, types);
        }
    }

    private static bool IsUnion(Type type)
    {
        return typeof(IUnion).IsAssignableFrom(type) && !typeof(IResult).IsAssignableFrom(type);
    }

    private static bool HasItsOwnStatus(Type type)
    {
        return typeof(ErrorResponse).IsAssignableFrom(type) || typeof(IResult).IsAssignableFrom(type);
    }
}
#endif
