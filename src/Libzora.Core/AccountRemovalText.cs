namespace Libzora.Core;

// The native and desktop confirmation flows share their wording and the exact
// confirmation tokens. Only the typed confirmation localizes; the wire verbs do not.
public sealed record AccountRemovalText(string DisableTitle, string DisableToken, string DisableWarning,
    string Disabled, string DeleteTitle, string DeleteToken, string DeleteWarning, string AppleRequired,
    string AppleUnavailable, string CheckStatus, string Deleted, string Review, string Pending, string Unknown, string ConfirmHint)
{
    public static AccountRemovalText For(int days)
    {
        var title = UiText.Get("停用账号");
        return new(title, UiText.IsChinese ? title : "DEACTIVATE",
            UiText.Get("停用后无法再登录，所有设备将退出。账号记录、权益记录及本地书库将保留。这不是删除账号。"),
            UiText.Get("账号已停用并退出登录。"),
            UiText.Get("删除账号"),
            UiText.Get("申请删除账号"),
            UiText.Get("删除账号和关联个人数据后无法恢复，所有设备将退出。买断或有历史权益的账号需人工审核，预计 {0} 天内处理。依法需保留的记录、本地书库和自备存储不受影响。", days),
            UiText.Get("请使用绑定的 Apple ID 验证身份。"),
            UiText.Get("请在支持 Apple 登录的设备上验证身份。"),
            UiText.Get("查询本机的删除申请"),
            UiText.Get("账号已删除。"),
            UiText.Get("删除申请已提交，等待人工审核。"),
            UiText.Get("删除申请正在处理。"),
            UiText.Get("暂时无法确认删除结果，请稍后在本机查询。"),
            UiText.Get("请输入“{0}”确认。"));
    }

    public string Describe(string status) => status switch
    {
        "deleted" => Deleted, "review" => Review, "pending" => Pending,
        "rejected" => UiText.Get("注销申请未获批准，账号未删除。请重新登录查看账号状态。"),
        "attention" => UiText.Get("注销尚未完成，需要进一步核查。请在本机查询后续结果，无需重复提交。"),
        _ => Unknown
    };
}
