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
var LPC_BRIDGE_LAST_KEY = '';
var LPC_BRIDGE_LAST_SEND_AT = 0;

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

    var selectedSheets = [];
    try {
        // 兼容 Excel 对象模型：ActiveWindow.SelectedSheets（多选子表一起打印时用于按顺序映射模板）。
        // 某些 WPS 版本不提供该属性，此时安静回退为仅活动表，不影响正常识别。
        var win = null;
        try { win = app.ActiveWindow; } catch (e) { }
        if (!win) {
            try {
                var wins = wb.Windows;
                if (wins) win = wins.Item(1);
            } catch (e) { }
        }
        var sel = win && win.SelectedSheets;
        if (sel) {
            var countValue = sel.Count;
            var count = typeof countValue === 'function' ? Number(countValue.call(sel)) : Number(countValue || 0);
            if (count > 1 && count <= 256 && Math.floor(count) === count) {
                for (var i = 1; i <= count; i++) {
                    try {
                        var name = String(sel.Item(i).Name || '');
                        if (!name || selectedSheets.indexOf(name) >= 0) { selectedSheets = []; break; }
                        selectedSheets.push(name);
                    } catch (e) { selectedSheets = []; break; }
                }
            }
        }
    } catch (e) {
        selectedSheets = [];
    }
    if (selectedSheets.length > 1 && selectedSheets.indexOf(sheetName) < 0) {
        selectedSheets = [];
    }

    return {
        bridgeId: LPC_BRIDGE_ID,
        workbookName: String(workbookName),
        workbookFullName: String(workbookFullName),
        sheetName: String(sheetName),
        selectedSheets: selectedSheets
    };
}

function lpcSendContext(force) {
    var context = lpcReadContext();
    if (!context) return;

    LPC_BRIDGE_LAST_CONTEXT = context.workbookName + ' / ' + context.sheetName;
    // 上下文未变化时不重复上报：旧版固定 250ms 一次 Image GET，WPS 常驻一天会产生 34 万次请求，
    // 也会让 WPS 自身 UI 变卡。事件（切换工作表/打印前）强制上报；定时器仅作 1s 心跳与变化检测。
    var contextKey = context.workbookFullName + '|' + context.sheetName + '|' + (context.selectedSheets || []).join('\u001f');
    var now = (new Date()).getTime();
    if (!force && contextKey === LPC_BRIDGE_LAST_KEY && now - LPC_BRIDGE_LAST_SEND_AT < 3000) {
        return;
    }

    LPC_BRIDGE_LAST_KEY = contextKey;
    LPC_BRIDGE_LAST_SEND_AT = now;
    var url = LPC_BRIDGE_URL
        + '?bridgeId=' + encodeURIComponent(context.bridgeId)
        + '&workbookName=' + encodeURIComponent(context.workbookName)
        + '&workbookFullName=' + encodeURIComponent(context.workbookFullName)
        + '&sheetName=' + encodeURIComponent(context.sheetName)
        + (context.selectedSheets && context.selectedSheets.length > 1
            ? '&selectedSheets=' + encodeURIComponent(JSON.stringify(context.selectedSheets))
            : '')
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
            apiEvent.AddApiEventListener('WorkbookBeforePrint', function () { lpcSendContext(true); });
            apiEvent.AddApiEventListener('SheetActivate', function () { lpcSendContext(true); });
            apiEvent.AddApiEventListener('WorkbookActivate', function () { lpcSendContext(true); });
            LPC_BRIDGE_EVENTS_REGISTERED = true;
        }
    } catch (e) { }
}

function lpcStartBridge() {
    if (LPC_BRIDGE_STARTED) return;
    LPC_BRIDGE_STARTED = true;
    lpcRegisterEvents();
    LPC_BRIDGE_TIMER = setInterval(function () { lpcSendContext(false); }, 1000);
    lpcSendContext(true);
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
