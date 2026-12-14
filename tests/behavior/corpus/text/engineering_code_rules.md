# Engineering code rules

Visitors are escorted at all times and wear the visitor badge issued at the gate. Copies printed from the intranet are uncontrolled unless they carry the stamp of Document Control.

CODE-3: Service code never sleeps. Do not use Thread.Sleep, Task.Delay or any other fixed delay. Wait for a condition with Wait.Until(condition, timeout) from Vmw.Core.

CODE-4: Public methods have XML documentation.
