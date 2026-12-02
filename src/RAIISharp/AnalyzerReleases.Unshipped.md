### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
RAII0001 | RAIISharp.Ownership | Warning | Owned value used after move
RAII0002 | RAIISharp.Ownership | Info | Owned value possibly used after move
RAII0003 | RAIISharp.Ownership | Warning | Owned value leaks
RAII0004 | RAIISharp.Ownership | Info | Owned value may leak
RAII0005 | RAIISharp.Ownership | Warning | Owned value disposed more than once
RAII0006 | RAIISharp.Ownership | Warning | Borrow escapes into a member
RAII0007 | RAIISharp.Ownership | Warning | Owned value is borrowed
RAII0008 | RAIISharp.Ownership | Warning | Borrowed value is consumed
RAII0009 | RAIISharp.Ownership | Warning | Owned value overwritten
RAII0010 | RAIISharp.Ownership | Warning | Owning value copied out of a member
RAII0011 | RAIISharp.Ownership | Warning | Reference level cannot be upgraded
RAII0012 | RAIISharp.Ownership | Warning | Disposable value copied through a reference
RAII0013 | RAIISharp.Ownership | Warning | Ref field borrows a tracked value
RAII0014 | RAIISharp.Ownership | Warning | Owned value used outside a releasing try
