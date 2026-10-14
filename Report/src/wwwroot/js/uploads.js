const sessions = new WeakMap();
export function initialize(panel, dotnet) {
    const input = panel.querySelector('input[type=file]');
    const picker = panel.querySelector('.upload-picker');
    const list = panel.querySelector('.upload-queue');
    const dropzone = panel.querySelector('.upload-dropzone');
    const state = { pending: [], outcomes: [], running: false, disposed: false, xhr: null };
    sessions.set(panel, state);
    const beforeLeave = event => { if (state.running || state.pending.length) { event.preventDefault(); event.returnValue = ''; } };
    window.addEventListener('beforeunload', beforeLeave);
    state.cleanup = () => window.removeEventListener('beforeunload', beforeLeave);
    function showQueueError(message) {
        const row = document.createElement('li');
        const name = document.createElement('span'); name.textContent = '上傳佇列';
        const status = document.createElement('span'); status.textContent = `失敗：${message}`;
        row.append(name, status); list.append(row);
    }
    async function enqueue(files) {
        const selectedFiles = Array.from(files ?? []);
        if (input.disabled || selectedFiles.length === 0) return;
        let operationId;
        try { operationId = await dotnet.invokeMethodAsync('CreateBatch'); }
        catch { showQueueError('無法建立上傳批次，請重新整理頁面後再試。'); return; }
        const path = panel.dataset.folder;
        const rootVersion = panel.dataset.rootVersion;
        const allowed = input.accept.toLowerCase().split(',');
        for (const file of selectedFiles) {
            const row = document.createElement('li');
            const name = document.createElement('span'); name.textContent = `${file.name} → ${path || '根'}`;
            const status = document.createElement('span'); status.textContent = '等待中';
            const progress = document.createElement('progress'); progress.max = 100; progress.value = 0;
            progress.setAttribute('aria-label', `${file.name} 上傳進度`);
            row.append(name, status, progress); list.append(row);
            const extension = file.name.includes('.') ? file.name.slice(file.name.lastIndexOf('.')).toLowerCase() : '';
            if (!allowed.includes(extension)) {
                const reason = '不允許此副檔名';
                status.textContent = `失敗：${reason}`; state.outcomes.push({ name: file.name, success: false, reason }); continue;
            }
            if (file.size > Number(panel.dataset.maxBytes)) {
                const reason = '超過單檔上限';
                status.textContent = `失敗：${reason}`; state.outcomes.push({ name: file.name, success: false, reason }); continue;
            }
            state.pending.push({ file, path, rootVersion, status, progress, operationId });
        }
        void run();
    }
    async function run() {
        if (state.running) return;
        state.running = true;
        input.disabled = true; picker.disabled = true;
        while (state.pending.length && !state.disposed) {
            const item = state.pending.shift();
            await new Promise(resolve => {
                const xhr = new XMLHttpRequest(); state.xhr = xhr;
                xhr.open('POST', new URL(`files/upload?path=${encodeURIComponent(item.path)}&name=${encodeURIComponent(item.file.name)}&rootVersion=${encodeURIComponent(item.rootVersion)}&operationId=${encodeURIComponent(item.operationId)}`, document.baseURI));
                xhr.setRequestHeader('RequestVerificationToken', panel.querySelector('input[name="__RequestVerificationToken"]').value);
                xhr.setRequestHeader('Content-Type', 'application/octet-stream');
                item.status.textContent = '上傳中';
                xhr.upload.onprogress = e => {
                    if (e.lengthComputable) item.progress.value = Math.round(e.loaded / e.total * 100);
                    if (e.loaded === e.total) item.status.textContent = '處理中';
                };
                xhr.onload = () => {
                    if (xhr.status >= 200 && xhr.status < 300) {
                        item.status.textContent = '完成'; item.progress.value = 100;
                        state.outcomes.push({ name: item.file.name, success: true, reason: '' });
                    }
                    else {
                        let message = '上傳失敗，請重新選取檔案重試。';
                        try { message = JSON.parse(xhr.responseText).message || message; } catch {}
                        item.status.textContent = `失敗：${message}`;
                        state.outcomes.push({ name: item.file.name, success: false, reason: message });
                    }
                    resolve();
                };
                xhr.onerror = () => {
                    const reason = '網路連線中斷，請重新選取檔案重試。';
                    item.status.textContent = `失敗：${reason}`;
                    state.outcomes.push({ name: item.file.name, success: false, reason }); resolve();
                };
                xhr.onabort = () => {
                    const reason = '已取消'; item.status.textContent = reason;
                    state.outcomes.push({ name: item.file.name, success: false, reason }); resolve();
                };
                xhr.send(item.file);
            });
        }
        state.running = false; state.xhr = null;
        if (!state.disposed) {
            const outcomes = state.outcomes.splice(0);
            const successCount = outcomes.filter(item => item.success).length;
            const failures = outcomes.filter(item => !item.success).map(item => `${item.name}：${item.reason}`);
            try { await dotnet.invokeMethodAsync('UploadCompleted', successCount, failures); } catch {}
            input.disabled = false; picker.disabled = false;
        }
    }
    input.onchange = () => {
        const selectedFiles = Array.from(input.files ?? []);
        input.value = '';
        void enqueue(selectedFiles);
    };
    picker.onclick = () => input.click();
    dropzone.ondragover = event => { event.preventDefault(); dropzone.classList.add('drag-over'); };
    dropzone.ondragleave = () => dropzone.classList.remove('drag-over');
    dropzone.ondrop = event => {
        event.preventDefault(); dropzone.classList.remove('drag-over');
        void enqueue(Array.from(event.dataTransfer?.files ?? []));
    };
}
export function dispose(panel) {
    const state = sessions.get(panel);
    if (!state) return;
    state.disposed = true; state.pending.length = 0; state.outcomes.length = 0; state.xhr?.abort(); state.cleanup();
    sessions.delete(panel);
}
