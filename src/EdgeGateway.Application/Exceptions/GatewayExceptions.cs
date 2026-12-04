namespace EdgeGateway.Application.Exceptions;

public sealed class GatewayNotFoundException(string message) : KeyNotFoundException(message);
public sealed class GatewayConflictException(string message, Exception? inner = null) : InvalidOperationException(message, inner);
public sealed class DeviceCommunicationException(string message, Exception? inner = null) : IOException(message, inner);
