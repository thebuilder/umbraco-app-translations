using TheBuilder.AppTranslations.Core.Messages;
using TheBuilder.AppTranslations.Core.Validation;

namespace TheBuilder.AppTranslations.Core.Sources;

/// <summary>
/// The end of every parser: turns one file's keys and values into messages, and rejects a repeated
/// key or a value that is not valid in the source's message syntax.
/// </summary>
internal sealed class SourceMessageBuilder(IMessageFormatValidator validator, string locale, MessageFormat format)
{
    private readonly HashSet<(string Namespace, string Key)> _seen = [];

    public TranslationSourceMessage Build(string messageNamespace, string key, string value)
    {
        if (!_seen.Add((messageNamespace, key)))
            throw new TranslationSourceFormatException($"Duplicate key '{messageNamespace}.{key}'.");

        var validation = validator.Validate(value, format);
        if (!validation.IsValid)
            throw new TranslationSourceFormatException($"Invalid {FormatName} message '{messageNamespace}.{key}': {validation.Error}");

        return new(
            messageNamespace, key, locale, value, format, validation.Arguments,
            TranslationMessageFingerprint.Compute(value, format, validation.Arguments));
    }

    private string FormatName => format switch
    {
        MessageFormat.Icu => "ICU",
        MessageFormat.I18NextV4 => "i18next v4",
        MessageFormat.PlainText => "plain-text",
        _ => format.ToString(),
    };
}
