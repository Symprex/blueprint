#pragma warning disable IDE0079
#pragma warning disable IDE0090
#pragma warning disable IDE1006
#nullable enable
namespace Blueprint.SourceGenerator.CodeWriter
{
    /// <summary>
    /// Builds the body for a single case within a SwitchBuilder.
    /// </summary>
    public sealed class SwitchCaseBuilder : IBuilder
    {
        private SwitchBuilder _parent { get; }
        private string _case { get; }
        private Action<ICodeWriter>? _content;
        private string _expressionValue = "null";

        /// <summary>
        /// Initializes a new instance of the <see cref="SwitchCaseBuilder"/> class.
        /// </summary>
        /// <param name="parent">The parent used by this operation.</param>
        /// <param name="case">The case used by this operation.</param>
        public SwitchCaseBuilder(SwitchBuilder parent, string @case)
        {
            this._parent = parent;
            this._case = @case;
        }

        /// <summary>
        /// Supplies the callback that writes the statements for this switch case.
        /// </summary>
        /// <param name="contentDelegate">A callback that writes the statements or expression for this case.</param>
        /// <returns>The same builder so fluent configuration can continue.</returns>
        public SwitchBuilder WithContent(Action<ICodeWriter> contentDelegate)
        {
            this._content = contentDelegate ?? EmptyBody;
            return this._parent;
        }

        /// <summary>
        /// Configures the expression emitted for this switch-expression case.
        /// </summary>
        /// <param name="returnValue">The expression to emit for this switch-expression arm.</param>
        /// <returns>The same builder so fluent configuration can continue.</returns>
        public SwitchBuilder WithExpression(string returnValue = "null")
        {
            this._expressionValue = returnValue;
            return this._parent;
        }

        /// <inheritdoc/>
        void IBuilder.Write(in SourceWriter writer)
        {
            if (this._parent.Expression)
            {
                this._content?.Invoke(writer);
            }
            else
            {
                writer.AppendLine($"case {this._case}:");
                writer.IncreaseIndent();
                this._content?.Invoke(writer);
                writer.AppendLine("break;");
                writer.DecreaseIndent();
            }
        }

        /// <summary>
        /// Writes this case as a switch-expression arm line with an optional trailing suffix (comma).
        /// </summary>
        /// <param name="writer">The code writer to emit to.</param>
        /// <param name="suffix">A trailing suffix such as "," to append after the arm.</param>
        internal void WriteExpressionArm(SourceWriter writer, string suffix)
        {
            writer.AppendLine($"{this._case} => {this._expressionValue}{suffix}");
        }

        private static void EmptyBody(ICodeWriter writer) { }
    }
}
