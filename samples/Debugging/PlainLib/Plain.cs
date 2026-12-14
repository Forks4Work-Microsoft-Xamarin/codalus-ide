namespace PlainLib;

public static class Plain
{
    public static int Square(int value)
    {
        var squared = value * value;
        if (squared > 100)
        {
            System.Console.WriteLine("large");
        }

        return squared;
    }
}
