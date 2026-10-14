namespace QoderSecs.Core.Messages;

public enum SecsItemType
{
    List,
    A,
    B,
    Boolean,
    I1,
    I2,
    I4,
    I8,
    U1,
    U2,
    U4,
    U8,
    F4,
    F8
}

public static class SecsItemTypes
{
    public static bool TryParse(string elementName, out SecsItemType type)
    {
        type = elementName switch
        {
            "L" => SecsItemType.List,
            "A" => SecsItemType.A,
            "B" => SecsItemType.B,
            "Boolean" => SecsItemType.Boolean,
            "I1" => SecsItemType.I1,
            "I2" => SecsItemType.I2,
            "I4" => SecsItemType.I4,
            "I8" => SecsItemType.I8,
            "U1" => SecsItemType.U1,
            "U2" => SecsItemType.U2,
            "U4" => SecsItemType.U4,
            "U8" => SecsItemType.U8,
            "F4" => SecsItemType.F4,
            "F8" => SecsItemType.F8,
            _ => SecsItemType.List
        };

        return elementName is "L" or "A" or "B" or "Boolean"
            or "I1" or "I2" or "I4" or "I8"
            or "U1" or "U2" or "U4" or "U8"
            or "F4" or "F8";
    }
}
