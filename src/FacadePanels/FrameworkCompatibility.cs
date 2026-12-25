#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    // Marker used by the compiler for init-only properties in records.
    internal static class IsExternalInit { }
}
#endif
