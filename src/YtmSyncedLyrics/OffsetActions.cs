using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;

namespace YtmSyncedLyrics;

public sealed class OffsetActionDefinition : IActionDefinition
{
    private readonly IActionExecutor _executor;

    public OffsetActionDefinition(string id, string name, string description, Action execute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(execute);

        Id = id;
        Name = LocalizedText.FromLiteral(name);
        Description = LocalizedText.FromLiteral(description);
        _executor = new CallbackActionExecutor(execute);
    }

    public string Id { get; }

    public LocalizedText Name { get; }

    public LocalizedText Description { get; }

    public IReadOnlyList<ActionParameter> Parameters => [];

    public IActionExecutor CreateExecutor() => _executor;

    private sealed class CallbackActionExecutor(Action execute) : IActionExecutor
    {
        public Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
        {
            _ = context;
            execute();
            return ActionResult.SucceededTask;
        }
    }
}