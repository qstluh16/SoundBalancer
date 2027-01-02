//! GDI+ 그리기 도구
use std::ptr::null_mut;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::Graphics::GdiPlus::*;
use windows::Win32::UI::WindowsAndMessaging::{GetIconInfo, HICON, ICONINFO};

/// 0xAARRGGBB
pub type Color = u32;
pub const fn rgb(c: u32) -> Color { 0xFF00_0000 | c }
pub const fn alpha(a: u32, c: Color) -> Color { a << 24 | c & 0xFF_FFFF }
pub const WHITE: Color = rgb(0xFFFFFF);

#[derive(Clone, Copy, PartialEq, Debug, Default)]
pub struct Box4 { pub x: f32, pub y: f32, pub w: f32, pub h: f32 }
impl Box4 {
    pub const fn new(x: f32, y: f32, w: f32, h: f32) -> Self { Self { x, y, w, h } }
    pub fn int(x: i32, y: i32, w: i32, h: i32) -> Self { Self { x: x as f32, y: y as f32, w: w as f32, h: h as f32 } }
    fn right(&self) -> f32 { self.x + self.w }
    fn bottom(&self) -> f32 { self.y + self.h }
}

/// 프로그램 시작 때 한 번
pub fn start() {
    let (mut t, i) = (0, GdiplusStartupInput { GdiplusVersion: 1, ..Default::default() });
    unsafe { GdiplusStartup(&mut t, &i, null_mut()) };
}

/// 끝나면 저절로 정리되는 GDI+ 물건
macro_rules! handle {
    ($name:ident, $raw:ty, $drop:expr) => {
        pub struct $name(*mut $raw);
        impl Drop for $name { fn drop(&mut self) { if !self.0.is_null() { unsafe { $drop(self.0) }; } } }
    };
}
handle!(Shape, GpPath, |p| GdipDeletePath(p));
handle!(Brush, GpSolidFill, |p: *mut GpSolidFill| GdipDeleteBrush(p.cast()));
handle!(Pen, GpPen, |p| GdipDeletePen(p));

impl Shape {
    /// 모서리가 둥근 네모
    pub fn rounded(r: Box4, radius: f32) -> Shape {
        let mut p = null_mut();
        let d = (radius * 2.0).min(r.w.min(r.h)).max(1.0);
        unsafe {
            GdipCreatePath(FillModeAlternate, &mut p);
            GdipAddPathArc(p, r.x, r.y, d, d, 180.0, 90.0);
            GdipAddPathArc(p, r.right() - d, r.y, d, d, 270.0, 90.0);
            GdipAddPathArc(p, r.right() - d, r.bottom() - d, d, d, 0.0, 90.0);
            GdipAddPathArc(p, r.x, r.bottom() - d, d, d, 90.0, 90.0);
            GdipClosePathFigure(p);
        }
        Shape(p)
    }
}

fn points(p: &[(f32, f32)]) -> Vec<PointF> { p.iter().map(|p| PointF { X: p.0, Y: p.1 }).collect() }
fn brush(c: Color) -> Brush { let mut p = null_mut(); unsafe { GdipCreateSolidFill(c, &mut p) }; Brush(p) }
pub fn pen(c: Color, width: f32) -> Pen { let mut p = null_mut(); unsafe { GdipCreatePen1(c, width, UnitWorld, &mut p) }; Pen(p) }
impl Pen {
    pub fn round_ends(self) -> Pen { unsafe { GdipSetPenStartCap(self.0, LineCapRound); GdipSetPenEndCap(self.0, LineCapRound); GdipSetPenLineJoin(self.0, LineJoinRound) }; self }
    /// 선을 도형 안쪽에 그림
    pub fn inset(self) -> Pen { unsafe { GdipSetPenMode(self.0, PenAlignmentInset) }; self }
}

/// 점 하나가 0xAARRGGBB 인 그림
pub struct Image { bmp: *mut GpBitmap, pub w: i32, pub h: i32, px: Vec<u32> }
impl Drop for Image { fn drop(&mut self) { unsafe { GdipDisposeImage(self.bmp.cast()) }; } }
impl Image {
    fn new(w: i32, h: i32, mut px: Vec<u32>) -> Image {
        let mut bmp = null_mut();
        unsafe { GdipCreateBitmapFromScan0(w, h, w * 4, 0x26200A /*32bppArgb*/, Some(px.as_mut_ptr().cast()), &mut bmp) };   // px 를 그대로 씀
        Image { bmp, w, h, px }
    }
    /// 아이콘의 그림 (투명한 부분까지)
    pub fn from_icon(icon: HICON) -> Option<Image> {
        unsafe {
            let mut i = ICONINFO::default();
            GetIconInfo(icon, &mut i).ok()?;
            let dc = GetDC(None);
            let read = |b: HBITMAP| {
                let mut m = BITMAP::default();
                GetObjectW(b.into(), size_of::<BITMAP>() as i32, Some((&raw mut m).cast()));
                let (w, h) = (m.bmWidth, m.bmHeight);
                let mut px = vec![0u32; (w * h).max(0) as usize];
                let mut info = BITMAPINFO { bmiHeader: BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: w, biHeight: -h, biPlanes: 1, biBitCount: 32, ..Default::default() }, ..Default::default() };
                let n = GetDIBits(dc, b, 0, h as u32, Some(px.as_mut_ptr().cast()), &mut info, DIB_RGB_COLORS);
                (n > 0 && w > 0).then_some((w, h, px))
            };
            let (color, mask) = (if i.hbmColor.is_invalid() { None } else { read(i.hbmColor) }, read(i.hbmMask));
            ReleaseDC(None, dc);
            let _ = DeleteObject(i.hbmColor.into());
            let _ = DeleteObject(i.hbmMask.into());
            let (w, h, mut px) = color?;
            if px.iter().all(|p| p >> 24 == 0) {   // 옛 아이콘: 투명한 곳이 따로 있음
                let m = mask.map(|m| m.2).unwrap_or_default();
                for (n, p) in px.iter_mut().enumerate() { *p = if m.get(n).is_some_and(|m| m & 0xFF_FFFF != 0) { 0 } else { rgb(*p) }; }
            }
            Some(Image::new(w, h, px))
        }
    }
    pub fn map(&self, f: impl Fn(Color) -> Color) -> Image { Image::new(self.w, self.h, self.px.iter().map(|p| f(*p)).collect()) }
    pub fn hicon(&self) -> HICON { let mut h = HICON::default(); unsafe { GdipCreateHICONFromBitmap(self.bmp, &mut h) }; h }
}

/// 그리는 판 (부드러운 테두리)
pub struct G(*mut GpGraphics);
impl Drop for G { fn drop(&mut self) { unsafe { GdipDeleteGraphics(self.0) }; } }
impl G {
    pub fn on_dc(dc: HDC) -> G {
        let mut g = null_mut();
        unsafe { GdipCreateFromHDC(dc, &mut g); GdipSetSmoothingMode(g, SmoothingModeAntiAlias) };
        G(g)
    }
    /// f 안에서만 옮기고 늘려서 그림
    pub fn scoped(&self, (dx, dy): (f32, f32), (sx, sy): (f32, f32), f: impl FnOnce()) {
        let mut s = 0;
        unsafe {
            GdipSaveGraphics(self.0, &mut s);
            GdipTranslateWorldTransform(self.0, dx, dy, MatrixOrderPrepend);
            GdipScaleWorldTransform(self.0, sx, sy, MatrixOrderPrepend);
            f();
            GdipRestoreGraphics(self.0, s);
        }
    }
    /// 이 도형 안에만 그림 (and: 거기서 이 네모 안만)
    pub fn clip(&self, s: &Shape, and: Option<Box4>) {
        unsafe {
            GdipSetClipPath(self.0, s.0, CombineModeReplace);
            if let Some(r) = and { GdipSetClipRect(self.0, r.x, r.y, r.w, r.h, CombineModeIntersect); }
        }
    }
    pub fn unclip(&self) { unsafe { GdipResetClip(self.0) }; }
    pub fn fill(&self, s: &Shape, c: Color) { unsafe { GdipFillPath(self.0, brush(c).0.cast(), s.0) }; }
    pub fn stroke(&self, s: &Shape, p: &Pen) { unsafe { GdipDrawPath(self.0, p.0, s.0) }; }
    pub fn lines(&self, p: &Pen, at: &[(f32, f32)]) { let v = points(at); unsafe { GdipDrawLines(self.0, p.0, v.as_ptr(), v.len() as i32) }; }
    pub fn rect(&self, r: Box4, c: Color) { unsafe { GdipFillRectangle(self.0, brush(c).0.cast(), r.x, r.y, r.w, r.h) }; }
    pub fn ellipse(&self, r: Box4, c: Color) { unsafe { GdipFillEllipse(self.0, brush(c).0.cast(), r.x, r.y, r.w, r.h) }; }
    pub fn circle(&self, r: Box4, p: &Pen) { unsafe { GdipDrawEllipse(self.0, p.0, r.x, r.y, r.w, r.h) }; }
    pub fn arc(&self, r: Box4, from: f32, sweep: f32, p: &Pen) { unsafe { GdipDrawArc(self.0, p.0, r.x, r.y, r.w, r.h, from, sweep) }; }
    pub fn round(&self, r: Box4, radius: f32, c: Color) { self.fill(&Shape::rounded(r, radius), c); }
    pub fn image(&self, i: &Image, r: Box4) {
        unsafe {
            GdipSetInterpolationMode(self.0, InterpolationModeHighQualityBicubic);
            GdipSetPixelOffsetMode(self.0, PixelOffsetModeHighQuality);
            GdipDrawImageRect(self.0, i.bmp.cast(), r.x, r.y, r.w, r.h);
        }
    }
}
