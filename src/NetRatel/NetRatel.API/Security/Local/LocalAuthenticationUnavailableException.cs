namespace NetRatel.API.Security.Local;

internal sealed class LocalAuthenticationUnavailableException(Exception? innerException = null)
    : Exception("Local authentication is temporarily unavailable.", innerException);
