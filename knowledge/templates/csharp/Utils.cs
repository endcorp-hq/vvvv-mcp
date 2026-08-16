// For examples, see:
// https://thegraybook.vvvv.org/reference/extending/writing-nodes.html#examples
//
// ImportAsIs is REQUIRED for your types to appear in vvvv's node browser.
[assembly: ImportAsIs(Namespace = "HDE", Category = "HDE")]

namespace HDE;

public static class Utils
{
    public static float DemoNode(float a, float b)
    {
        return a + b;
    }
}
