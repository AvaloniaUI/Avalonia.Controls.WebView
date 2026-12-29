using System;

namespace Avalonia.Controls;

/// <summary>
/// Thrown when a script passed to InvokeScript fails.
/// </summary>
public class JavaScriptException(string message, Exception? innerException = null)
    : Exception(message, innerException);
