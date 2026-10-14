async function copyText(value) {
    if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(value);
        return;
    }
    const area = document.createElement("textarea");
    area.value = value;
    area.setAttribute("readonly", "");
    area.style.position = "fixed";
    area.style.opacity = "0";
    document.body.appendChild(area);
    area.select();
    const copied = document.execCommand("copy");
    area.remove();
    if (!copied) throw new Error("瀏覽器無法存取剪貼簿，請允許剪貼簿權限後再試。");
}

export async function createAndCopyShareLink(formId, path, rootVersion) {
    const form = document.getElementById(formId);
    const token = form?.querySelector('input[name="__RequestVerificationToken"]')?.value;
    if (!token) throw new Error("頁面驗證資料不存在，請重新整理後再試。");
    const response = await fetch(new URL("files/share-link", document.baseURI), {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "Content-Type": "application/json",
            "RequestVerificationToken": token
        },
        body: JSON.stringify({ path, rootVersion })
    });
    const result = await response.json().catch(() => null);
    if (!response.ok) throw new Error(result?.message || "無法建立下載連結，請重新登入或稍後再試。");
    await copyText(result.url);
    return result.expiresAtUtc;
}
