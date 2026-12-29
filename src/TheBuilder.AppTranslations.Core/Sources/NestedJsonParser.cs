using System.Text.Json;
using TheBuilder.AppTranslations.Core.Messages;
using TheBuilder.AppTranslations.Core.Validation;

namespace TheBuilder.AppTranslations.Core.Sources;

internal sealed class NestedJsonParser(IMessageFormatValidator validator) : ITranslationSourceParser
{
    public async IAsyncEnumerable<TranslationSourceMessage> ParseAsync(
        TranslationSourcePayload payload,
        TranslationParserOptions options,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(payload.Content, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind is not JsonValueKind.Object)
            throw new TranslationSourceFormatException("The translation source root must be a JSON object.");

        var messages = new List<(string Namespace, string Key, string Value)>();
        if (options.NamespaceMode is NamespaceMode.Fixed)
            Flatten(document.RootElement, options.Namespace, null, messages);
        else
            FlattenFirstSegments(document.RootElement, messages);

        var builder = new SourceMessageBuilder(validator, payload.Locale, options.MessageFormat);
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return builder.Build(message.Namespace, message.Key, message.Value);
        }
    }

    private static void FlattenFirstSegments(JsonElement root, List<(string Namespace, string Key, string Value)> messages)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind is not JsonValueKind.Object)
                throw new TranslationSourceFormatException($"Namespace '{property.Name}' must contain an object.");
            Flatten(property.Value, property.Name, null, messages);
        }
    }

    private static void Flatten(
        JsonElement element,
        string messageNamespace,
        string? prefix,
        List<(string Namespace, string Key, string Value)> messages)
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}.{property.Name}";
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.Object:
                    Flatten(property.Value, messageNamespace, key, messages);
                    break;
                case JsonValueKind.String:
                    messages.Add((messageNamespace, key, property.Value.GetString() ?? string.Empty));
                    break;
                default:
                    throw new TranslationSourceFormatException($"Message '{messageNamespace}.{key}' must be a string.");
            }
        }
    }
}

public sealed class TranslationSourceFormatException(string message) : Exception(message);
