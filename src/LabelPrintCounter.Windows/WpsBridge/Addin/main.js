/**
 * 标签打印记数 - WPS 模板识别桥接加载项
 *
 * 只读读取 WPS 表格当前活动工作簿/工作表，并通过本机回环 HTTP 上报给“标签打印记数”。
 * 不修改文档、不打开/关闭工作簿；控制台或网络异常不影响 WPS 正常使用。
 */

var LPC_BRIDGE_ID = 'labelprintcounterbridge';
var LPC_BRIDGE_URL = 'http://127.0.0.1:__BRIDGE_PORT__/office-context';
var LPC_BRIDGE_STARTED = false;
var LPC_BRIDGE_TIMER = null;
var LPC_BRIDGE_LAST_SEND_OK = null;
var LPC_BRIDGE_LAST_CONTEXT = '尚未读取到工作簿';
var LPC_BRIDGE_EVENTS_REGISTERED = false;

function lpcGetApplication() {
    try {
        if (typeof Application !== 'undefined' && Application) {
            return Application;
        }
    } catch (e) { }

    try {
        if (typeof wps !== 'undefined' && wps && wps.EtApplication) {
            return wps.EtApplication();
        }
    } catch (e) { }

    return null;
}

function lpcReadContext() {
    var app = lpcGetApplication();
    if (!app) return null;

    var wb = null;
    var sheet = null;
    try { wb = app.ActiveWorkbook; } catch (e) { }
    if (!wb) return null;

    try { sheet = wb.ActiveSheet; } catch (e) { }
    if (!sheet) {
        try { sheet = app.ActiveSheet; } catch (e) { }
    }
    if (!sheet) return null;

    var workbookName = '';
    var workbookFullName = '';
    var sheetName = '';
    try { workbookName = wb.Name || ''; } catch (e) { }
    try { workbookFullName = wb.FullName || ''; } catch (e) { }
    try { sheetName = sheet.Name || ''; } catch (e) { }
    if (!workbookName || !sheetName) return null;

    return {
        bridgeId: LPC_BRIDGE_ID,
        workbookName: String(workbookName),
        workbookFullName: String(workbookFullName),
        sheetName: String(sheetName)
    };
}

function lpcSendContext() {
    var context = lpcReadContext();
    if (!context) return;

    LPC_BRIDGE_LAST_CONTEXT = context.workbookName + ' / ' + context.sheetName;
    var url = LPC_BRIDGE_URL
        + '?bridgeId=' + encodeURIComponent(context.bridgeId)
        + '&workbookName=' + encodeURIComponent(context.workbookName)
        + '&workbookFullName=' + encodeURIComponent(context.workbookFullName)
        + '&sheetName=' + encodeURIComponent(context.sheetName)
        + '&_=' + (new Date().getTime());

    // 本地加载项的页面可能以 file:// 或受限制的来源加载；图片 GET 不受 CORS 限制，作为主通道。
    if (typeof Image !== 'undefined') {
        try {
            var image = new Image();
            image.onload = function () { LPC_BRIDGE_LAST_SEND_OK = true; };
            image.onerror = function () { LPC_BRIDGE_LAST_SEND_OK = false; };
            image.src = url;
            return;
        } catch (e) {
            LPC_BRIDGE_LAST_SEND_OK = false;
        }
    }

    lpcSendContextByXhr(context);
}

function lpcSendContextByXhr(context) {
    if (typeof XMLHttpRequest === 'undefined') {
        LPC_BRIDGE_LAST_SEND_OK = false;
        return;
    }

    try {
        var xhr = new XMLHttpRequest();
        xhr.open('POST', LPC_BRIDGE_URL, true);
        xhr.setRequestHeader('Content-Type', 'text/plain;charset=UTF-8');
        xhr.onreadystatechange = function () {
            if (xhr.readyState === 4) {
                LPC_BRIDGE_LAST_SEND_OK = xhr.status >= 200 && xhr.status < 300;
            }
        };
        xhr.onerror = function () {
            LPC_BRIDGE_LAST_SEND_OK = false;
        };
        xhr.send(JSON.stringify(context));
    } catch (e) {
        LPC_BRIDGE_LAST_SEND_OK = false;
    }
}

function lpcRegisterEvents() {
    if (LPC_BRIDGE_EVENTS_REGISTERED) return;
    try {
        var app = lpcGetApplication();
        var apiEvent = null;
        if (app && app.ApiEvent) {
            apiEvent = app.ApiEvent;
        } else if (typeof wps !== 'undefined' && wps && wps.ApiEvent) {
            apiEvent = wps.ApiEvent;
        }

        if (apiEvent && apiEvent.AddApiEventListener) {
            apiEvent.AddApiEventListener('WorkbookBeforePrint', function () { lpcSendContext(); });
            apiEvent.AddApiEventListener('SheetActivate', function () { lpcSendContext(); });
            apiEvent.AddApiEventListener('WorkbookActivate', function () { lpcSendContext(); });
            LPC_BRIDGE_EVENTS_REGISTERED = true;
        }
    } catch (e) { }
}

function lpcStartBridge() {
    if (LPC_BRIDGE_STARTED) return;
    LPC_BRIDGE_STARTED = true;
    lpcRegisterEvents();
    LPC_BRIDGE_TIMER = setInterval(lpcSendContext, 250);
    lpcSendContext();
}

// WPS ribbon.xml 回调：加载完成时兜底启动。
function OnAddinLoad(ribbonUI) {
    lpcStartBridge();
}

// WPS ribbon.xml 回调：用户点击“桥接状态”时显示当前上下文与上报状态。
function ribbonCheckStatus(control) {
    var text = '标签打印记数 - 模板识别桥接\n\n';
    text += '桥接地址：' + LPC_BRIDGE_URL + '\n';
    text += '当前工作簿 / 工作表：' + LPC_BRIDGE_LAST_CONTEXT + '\n';
    if (LPC_BRIDGE_LAST_SEND_OK === true) {
        text += '上报状态：正常\n';
    } else if (LPC_BRIDGE_LAST_SEND_OK === false) {
        text += '上报状态：未连接（请确认“标签打印记数”正在运行）\n';
    } else {
        text += '上报状态：等待首次上报\n';
    }
    text += '提示：保持本加载项启用；打印时自动识别当前工作表，无需额外操作。';
    try { alert(text); } catch (e) { }
}

// 脚本加载后立即启动，不依赖功能区回调；OnAddinLoad 仍会兜底启动。
lpcStartBridge();
