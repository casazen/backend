namespace Casazen.Core.Marketing;

// The name of a system group in a language, from the resources of the API: the row keeps the name in the org's language for the texts that read
// it as it is (the campaign, the prompt of the AI, the pushes), and every screen names the group in the language of the reader.
public interface IMarketingSegmentNames
{
    string Name(string systemKey, string? propertyName, string language);
}
