namespace Casazen.Core.Agents.Contracts;

/// <summary>The names of the jobs CasaZen does by itself, in the language of who reads. They are ours, not of the host, so they are not in the database.</summary>
public interface IAgentBuiltinTexts
{
    string Name(string key);

    string Goal(string key);
}
