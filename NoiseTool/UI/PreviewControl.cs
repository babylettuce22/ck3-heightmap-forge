using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace NoiseTesting.UI
{
    /// <summary>Pannable, zoomable image view for the pipeline output.</summary>
    public sealed class PreviewControl : Control
    {
        private Bitmap? _image;
        private float _zoom = 1f;
        private PointF _offset;
        private bool _fitPending = true;

        private bool _dragging;
        private Point _dragStart;
        private PointF _offsetStart;

        public PreviewControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(28, 30, 36);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string StatusText { get; set; } = "";

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Bitmap? Image
        {
            get => _image;
            set
            {
                var old = _image;
                _image = value;
                if (_fitPending) ZoomToFit();
                Invalidate();
                old?.Dispose();
            }
        }

        public void ZoomToFit()
        {
            if (_image is null || ClientSize.Width < 2 || ClientSize.Height < 2) return;
            float sx = (float)ClientSize.Width / _image.Width;
            float sy = (float)ClientSize.Height / _image.Height;
            _zoom = MathF.Min(sx, sy) * 0.96f;
            _offset = new PointF(
                (ClientSize.Width - _image.Width * _zoom) / 2f,
                (ClientSize.Height - _image.Height * _zoom) / 2f);
            _fitPending = false;
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_fitPending) ZoomToFit();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _dragStart = e.Location;
            _offsetStart = _offset;
            Cursor = Cursors.SizeAll;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            _offset = new PointF(
                _offsetStart.X + (e.X - _dragStart.X),
                _offsetStart.Y + (e.Y - _dragStart.Y));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            Cursor = Cursors.Default;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            ZoomToFit();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_image is null) return;

            float factor = e.Delta > 0 ? 1.15f : 1f / 1.15f;
            float newZoom = Math.Clamp(_zoom * factor, 0.02f, 40f);
            factor = newZoom / _zoom;

            // Keep the point under the cursor anchored.
            _offset = new PointF(
                e.X - (e.X - _offset.X) * factor,
                e.Y - (e.Y - _offset.Y) * factor);
            _zoom = newZoom;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);

            if (_image is null)
            {
                TextRenderer.DrawText(g, "No preview yet — press Generate.", Font,
                    ClientRectangle, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            // Nearest-neighbour when magnified so you can inspect actual pixel values.
            g.InterpolationMode = _zoom >= 1.5f ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var dest = new RectangleF(_offset.X, _offset.Y, _image.Width * _zoom, _image.Height * _zoom);
            g.DrawImage(_image, dest);

            using var pen = new Pen(Color.FromArgb(70, 255, 255, 255));
            g.DrawRectangle(pen, dest.X, dest.Y, dest.Width, dest.Height);

            string info = $"{_image.Width} x {_image.Height}   {_zoom * 100f:0}%";
            if (!string.IsNullOrEmpty(StatusText)) info = StatusText + "    " + info;
            TextRenderer.DrawText(g, info, Font, new Point(8, 6), Color.FromArgb(190, 200, 215));
        }
    }
}
