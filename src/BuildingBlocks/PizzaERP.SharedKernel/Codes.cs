namespace PizzaERP.SharedKernel;

public enum OrderType { DINE_IN, CARRY_OUT, DELIVERY }
public enum OrderStatus { SENT_TO_KITCHEN, READY, OUT_FOR_DELIVERY, COMPLETED, CANCELLED }
public enum KitchenStatus { WAITING, BAKING, DONE, NOT_APPLICABLE }

public static class RoleCode
{
    public const string STORE_MGR = "STORE_MGR";
    public const string ASST_MGR = "ASST_MGR";
    public const string BO_STAFF = "BO_STAFF";
    public const string PO_STAFF = "PO_STAFF";
}

public static class PermissionCode
{
    public const string POS_ORDER = "POS_ORDER";
    public const string KITCHEN_COOK = "KITCHEN_COOK";
    public const string DELIVERY_TAKE = "DELIVERY_TAKE";
    public const string INV_COUNT = "INV_COUNT";
    public const string INV_APPROVE = "INV_APPROVE";
}
