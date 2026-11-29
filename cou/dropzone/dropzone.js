
// COU: turns each page-level file field (input[type=file].form-control, small ones too, but not those in table rows or
// squeezed into a line with a max-width, like the inspection photo field) into a
// drag-and-drop box. The real file input stays in the form, stretched invisibly over the box, so clicking still opens
// the file picker, a dropped file goes straight into it, and the form posts exactly as before.
// Appended to menu.js by cou/Dockerfile, so no original page or layout is edited.
(() => {
    const touch = window.matchMedia && matchMedia('(pointer: coarse)').matches;

    const accepts = (input, file) => {
        const list = (input.getAttribute('accept') || '').split(',').map(s => s.trim().toLowerCase()).filter(Boolean);
        if (!list.length) return true;
        const name = file.name.toLowerCase(), type = (file.type || '').toLowerCase();
        return list.some(a => a.startsWith('.') ? name.endsWith(a)
            : a.endsWith('/*') ? type.startsWith(a.slice(0, -1)) : type === a);
    };

    const enhance = input => {
        if (input.dataset.couDrop || input.closest('td') || input.style.maxWidth) return;
        input.dataset.couDrop = '1';

        const zone = document.createElement('div');
        zone.className = 'cou-drop';
        const text = document.createElement('div');
        text.className = 'cou-drop-text';
        const kinds = (input.getAttribute('accept') || '').split(',').map(s => s.trim())
            .filter(s => s.startsWith('.')).map(s => s.slice(1).toUpperCase());
        const what = kinds.length ? kinds.join(' / ') + ' file' : 'file';
        const prompt = touch ? `Tap to choose a ${what}` : `Drag and drop a ${what} here, or click to browse`;
        input.parentNode.insertBefore(zone, input);
        zone.append(text, input);

        const show = () => {
            const files = [...(input.files || [])];
            zone.classList.toggle('cou-drop-has', files.length > 0);
            text.textContent = files.length ? files.map(f => f.name).join(', ') : prompt;
        };
        show();

        let depth = 0;
        zone.addEventListener('dragenter', () => { depth++; zone.classList.add('cou-drop-over'); });
        zone.addEventListener('dragleave', () => { if (--depth <= 0) { depth = 0; zone.classList.remove('cou-drop-over'); } });
        zone.addEventListener('drop', () => { depth = 0; zone.classList.remove('cou-drop-over'); });

        input.addEventListener('change', () => {
            const bad = [...(input.files || [])].find(f => !accepts(input, f));
            if (bad) {
                input.value = '';
                show();
                text.textContent = `${bad.name} isn't a ${what}. ${prompt}.`;
                zone.classList.add('cou-drop-bad');
                return;
            }
            zone.classList.remove('cou-drop-bad');
            show();
        });
        input.form?.addEventListener('reset', () => setTimeout(show));
    };

    const run = () => document.querySelectorAll('input[type=file].form-control').forEach(enhance);
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', run); else run();

    // A file dropped beside the box would otherwise make the browser open it and leave the page
    ['dragover', 'drop'].forEach(ev => window.addEventListener(ev, e => {
        if (!(e.target instanceof Element && e.target.closest('.cou-drop'))) e.preventDefault();
    }));
})();
