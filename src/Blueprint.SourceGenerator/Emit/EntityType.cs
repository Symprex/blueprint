namespace Blueprint.SourceGenerator.Emit
{
    /// <summary>
    /// Identifies the high-level declaration kind that a generated source artifact represents.
    /// </summary>
    internal enum EntityType
    {
        /// <summary>
        /// Use this when the generated artifact should emit a class declaration.
        /// </summary>
        Class,

        /// <summary>
        /// Use this when the generated artifact should emit a struct declaration.
        /// </summary>
        Struct,

        /// <summary>
        /// Use this when the generated artifact should emit an enum declaration.
        /// </summary>
        Enum
    }
}
