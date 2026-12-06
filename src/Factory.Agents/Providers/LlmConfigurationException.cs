namespace Factory.Agents.Providers;

public sealed class LlmConfigurationException : InvalidOperationException
{
    public LlmConfigurationException(string message)
        : base(message)
    {
    }

    public LlmConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
