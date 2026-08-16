// For examples, see:
// https://thegraybook.vvvv.org/reference/extending/writing-nodes.html#examples
//
// ImportAsIs is REQUIRED for your types to appear in vvvv's node browser.
// - Namespace: strip this prefix from all C# namespaces before building the category path.
// - Category:  root category name shown in the node browser.
// Importing is RECURSIVE — every sub-namespace below "HDE" is also imported.
// Resolution is first-wins: declare specific ImportNamespace entries before broad ones.
// (VL.Core.Import is a global using in Template.csproj — no 'using' directive needed here.)
[assembly: ImportAsIs(Namespace = "HDE", Category = "HDE")]

namespace HDE;

[ProcessNode]
public class Process
{
    private int _value;

    public int Update(int increment)
    {
        return _value += increment;
    }
}
