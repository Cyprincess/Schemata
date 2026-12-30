namespace Schemata.Insight.Skeleton;

/// <summary>Constants used by the Insight domain.</summary>
public static class InsightConstants
{
    public static class Contracts
    {
        public const string Query = "insight.v1.query";
    }

    /// <summary>Well-known keys for Insight request-handler registrations.</summary>
    public static class Handlers
    {
        /// <summary>The Foundation handler used when no optional wrapper replaces the unkeyed alias.</summary>
        public const string Default = "default";
    }

    /// <summary>Operation names checked by Insight authorization.</summary>
    public static class Operations
    {
        /// <summary>The Insight query operation.</summary>
        public const string Insight = "Insight";
    }

    /// <summary>Well-known reason codes Insight reports for rejected requests.</summary>
    public static class Reasons
    {
        public const string UnknownSourceName                 = "UNKNOWN_SOURCE_NAME";
        public const string UnknownExpressionLanguage         = "UNKNOWN_EXPRESSION_LANGUAGE";
        public const string InvalidExpression                 = "INVALID_EXPRESSION";
        public const string InvalidArgument                   = "INVALID_ARGUMENT";
        public const string Unimplemented                     = "UNIMPLEMENTED";
        public const string ExpressionLanguageNotValueCapable = "EXPRESSION_LANGUAGE_NOT_VALUE_CAPABLE";
    }
}
