
window.KeyboardBridge = {
    init: function () {
        document.addEventListener('keydown', function (e) {
            if (e.ctrlKey && e.key === 'k') {
                e.preventDefault();
                console.log('CTRL+K triggered');
            }
        });
    }
};
