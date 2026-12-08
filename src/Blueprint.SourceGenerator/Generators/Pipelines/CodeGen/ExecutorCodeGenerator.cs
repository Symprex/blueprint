using Blueprint.SourceGenerator.CodeWriter;
using Blueprint.SourceGenerator.Helpers;

namespace Blueprint.SourceGenerator.Generators.Pipelines;

/// <summary>
/// Generates the BlueprintAppExecutor code with all pipeline registrations.
/// </summary>
internal static class ExecutorCodeGenerator
{
    /// <summary>
    /// Generates the complete executor class with all pipeline registrations.
    /// </summary>
    /// <param name="model">The compilation model containing the app type and generated pipelines to register.</param>
    /// <returns>The generated executor source for the Blueprint app.</returns>
    public static string GenerateExecutor(PipelineCompilationModel model)
    {
        var codeBuilder = model.AppNamespace.Length == 0
            ? CodeBuilder.CreateInGlobalNamespace()
            : CodeBuilder.Create(model.AppNamespace);

        var classBuilder = codeBuilder.AddClass($"{model.AppTypeName}Executor")
            .MakePublicClass()
            .Sealed()
            .SetBaseClass("Blueprint.BlueprintAppExecutor");

        classBuilder.AddConstructor()
            .AddParameter("Microsoft.Extensions.Logging.ILoggerFactory", "loggerFactory")
            .AddParameter(GeneratedNamespace.Qualify(model.AppNamespace, model.AppTypeName), "app")
            .AddParameter("System.IServiceProvider", "serviceProvider")
            .WithBaseCallArguments("app")
            .WithBody(
                writer =>
                {
                    // An app whose scan allows it to be empty has no pipelines to give the services to.
                    if (model.Handlers.Count > 0)
                    {
                        writer.AppendLine("var pipelineServices = new Blueprint.Runtime.Exec.PipelineServices(serviceProvider);");
                    }

                    foreach (var handler in model.Handlers)
                    {
                        var pipelineType = $"Blueprint.Generated.{handler.PipelineClassName}";
                        writer.AppendLine($"this.Register(typeof({handler.OperationTypeFullName}), new {pipelineType}(loggerFactory, pipelineServices));");
                    }

                    // Freeze the pipeline dictionary after all registrations for optimal dispatch performance
                    writer.AppendLine("this.Freeze();");
                });

        return codeBuilder.Build();
    }
}
