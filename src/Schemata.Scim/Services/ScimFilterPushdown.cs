using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Schemata.Scim.Models;

namespace Schemata.Scim.Services;

/// <summary>Extracts simple equality predicates from parsed SCIM filter expressions for store pushdown.</summary>
public static class ScimFilterPushdown
{
    /// <summary>Collects string equality values targeting <paramref name="attributeName" /> across conjunctive filters.</summary>
    /// <param name="expression">The parsed SCIM filter expression.</param>
    /// <param name="attributeName">The root attribute name to match case-insensitively.</param>
    /// <param name="values">The destination list receiving matched literal string values.</param>
    public static void CollectEqualities(
        ScimFilterExpression? expression,
        string attributeName,
        List<string> values
    ) {
        switch (expression) {
            case ScimAttributeExpression {
                Operator: ScimComparisonOperator.Eq,
                Path.SubAttribute: null,
                Path.Name: var name,
                Value: JsonValue scalar,
            } when string.Equals(name, attributeName, StringComparison.OrdinalIgnoreCase)
                && scalar.TryGetValue<string>(out var text):
                values.Add(text);
                break;
            case ScimLogicalExpression { Operator: ScimLogicalOperator.And } logical:
                CollectEqualities(logical.Left, attributeName, values);
                CollectEqualities(logical.Right, attributeName, values);
                break;
        }
    }

    /// <summary>Creates an empty SCIM search result preserving the request's <see cref="ScimSearchRequest.StartIndex" />.</summary>
    /// <param name="request">The incoming search request.</param>
    /// <returns>An empty <see cref="ScimSearchResult" />.</returns>
    public static ScimSearchResult EmptyResult(ScimSearchRequest request) {
        return new() {
            TotalResults = 0,
            StartIndex = request.StartIndex,
            Resources = [],
        };
    }
}
