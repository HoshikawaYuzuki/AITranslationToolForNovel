namespace Basi.Core.Models;

/// <summary>
/// Execution mode controlling whether translation injects Story Memory and neighboring segment context.
/// </summary>
public enum TranslationMode
{
    ContextAware = 0,
    Direct = 1
}
