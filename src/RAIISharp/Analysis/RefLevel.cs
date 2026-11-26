namespace RAIISharp.Analysis
{
    /// <summary>
    /// Access level of a slot. The levels are ordered owner &gt; reference &gt; read-only reference: a
    /// higher level may be used as a lower one, never the other way around, and only
    /// <see cref="Owner"/> takes or releases the resource.
    /// </summary>
    internal enum RefLevel
    {
        /// <summary>Read-only reference: aliases an owner without allowing mutation or disposal.</summary>
        ReadOnlyRef = 0,

        /// <summary>Reference: an alias that may write members and dispose, but never own a whole value.</summary>
        Ref = 1,

        /// <summary>Owner: the only level that disposes, transfers or is disposed at scope exit.</summary>
        Owner = 2,
    }
}
