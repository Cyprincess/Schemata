namespace Schemata.Flow.Skeleton;

/// <summary>
///     Well-known constant values for the flow domain.
/// </summary>
public static class FlowConstants
{
    public static class Contracts
    {
        public const string ListDefinitions = "flow.v1.list-definitions";
        public const string Start = "flow.v1.start";
        public const string Complete = "flow.v1.complete";
        public const string Correlate = "flow.v1.correlate";
        public const string Signal = "flow.v1.signal";
        public const string Terminate = "flow.v1.terminate";
        public const string CancelToken = "flow.v1.cancel-token";
        public const string RunEvent = "flow.v1.run-event";
        internal const string TriggerConditionNotMet = "flow.v1.trigger-condition-not-met";
    }

    /// <summary>Stable names of published Flow lifecycle events.</summary>
    public static class Events
    {
        public const string ProcessStarted = "schemata/flow/process.started";
        public const string ProcessCompleted = "schemata/flow/process.completed";
        public const string ProcessFailed = "schemata/flow/process.failed";
        public const string TransitionMade = "schemata/flow/transition.made";
    }

    /// <summary>Subscription kind and message correlation keys used by the Flow event bridge.</summary>
    public static class EventSubscriptions
    {
        public const string Kind = "flow";
        public const string ProcessKey = "flow-process";
        public const string TokenKey = "flow-token";
    }

    #region Nested type: Engines

    /// <summary>
    ///     Well-known flow engine identifiers. Each names a keyed <c>IFlowRuntime</c> registration.
    /// </summary>
    public static class Engines
    {
        /// <summary>The built-in single-token state machine engine, covering a subset of BPMN 2.0.2.</summary>
        public const string StateMachine = "statemachine";

        /// <summary>The full BPMN 2.0.2 engine shipped by <c>Schemata.Flow.Bpmn</c>.</summary>
        public const string Bpmn = "bpmn";
    }

    #endregion

    #region Nested type: ErrorReasons

    /// <summary>Flow-specific AIP-193 error reason identifiers.</summary>
    public static class ErrorReasons
    {
        /// <summary>The named token does not exist on the addressed process (Status NOT_FOUND).</summary>
        public const string ProcessTokenNotFound = "PROCESS_TOKEN_NOT_FOUND";

        /// <summary>The addressed token is suspended, terminal, or otherwise not ready to receive the operation (Status FAILED_PRECONDITION).</summary>
        public const string ProcessTokenNotReady = "PROCESS_TOKEN_NOT_READY";

        /// <summary>The process has more than one ready token and the caller did not disambiguate (Status FAILED_PRECONDITION).</summary>
        public const string ProcessTokenAmbiguous = "PROCESS_TOKEN_AMBIGUOUS";

        /// <summary>A registered process references a BPMN-only AST node that the state-machine engine cannot run (Status FAILED_PRECONDITION).</summary>
        public const string StateMachineRequiresBpmnEngine = "STATE_MACHINE_REQUIRES_BPMN_ENGINE";

        /// <summary>The outcome of a recorded external effect is indeterminate and the receiver supports neither query nor dedupe (Status INTERNAL).</summary>
        public const string FlowEffectOutcomeUnknown = "FLOW_EFFECT_OUTCOME_UNKNOWN";
    }

    #endregion

    #region Nested type: Handlers

    /// <summary>Well-known keys for Flow request-handler registrations.</summary>
    public static class Handlers
    {
        /// <summary>The Foundation handler used when no optional wrapper replaces the unkeyed alias.</summary>
        public const string Default = "default";
    }

    #endregion

    #region Nested type: Operations

    /// <summary>Operation names used by Flow resource methods and internal dispatch.</summary>
    public static class Operations
    {
        /// <summary>Starts a new process instance from a definition.</summary>
        public const string Start = "start";

        /// <summary>Completes the current activity of a process instance.</summary>
        public const string Complete = "complete";

        /// <summary>Correlates a named message to a process instance.</summary>
        public const string Correlate = "correlate";

        /// <summary>Broadcasts a signal to every waiting process instance.</summary>
        public const string Signal = "signal";

        /// <summary>Delivers a named signal to one candidate process.</summary>
        public const string Deliver = "deliver";

        /// <summary>Terminates a process instance.</summary>
        public const string Terminate = "terminate";

        /// <summary>Cancels one process token.</summary>
        public const string Cancel = "cancel";

        /// <summary>Runs an addressed internal Flow event.</summary>
        public const string RunEvent = "run-event";
    }

    #endregion

    #region Nested type: Routes

    /// <summary>
    ///     HTTP paths owned by the Flow management surface.
    /// </summary>
    public static class Routes
    {
        /// <summary>The definitions collection path.</summary>
        public const string Definitions = "/v1/processes:definitions";
    }

    #endregion

    public static class LinkOperations
    {
        public const string Definitions = "flow.definitions";
    }

    #region Nested type: Effects

    /// <summary>Well-known names for external-effect intent recording.</summary>
    public static class Effects
    {
        /// <summary>Token bookkeeping key holding the per-token in-transition effect sequence.</summary>
        public const string SequenceKey = "effectSequence";

        /// <summary>Request id path segment separating the token canonical name from the effect ordinal.</summary>
        public const string RequestIdSegment = "effects";
    }

    #endregion
}
