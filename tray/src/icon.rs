//! Draws the icon, so that it looks the same with any icon theme.

use proton_drive_linux_client::Health;
use ksni::Icon;

const BLUE: [f32; 3] = [122.0, 162.0, 247.0];
const GREY: [f32; 3] = [140.0, 145.0, 160.0];
const AMBER: [f32; 3] = [240.0, 170.0, 60.0];
const RED: [f32; 3] = [235.0, 85.0, 95.0];
const WHITE: [f32; 3] = [255.0; 3];

pub fn all(health: Health) -> Vec<Icon> {
    [22, 32, 48].into_iter().map(|size| draw(size, health)).collect()
}

/// Signed distance to a circle, in units of the icon size.
fn circle(x: f32, y: f32, cx: f32, cy: f32, r: f32) -> f32 {
    ((x - cx).powi(2) + (y - cy).powi(2)).sqrt() - r
}

fn segment(x: f32, y: f32, a: (f32, f32), b: (f32, f32), r: f32) -> f32 {
    let (dx, dy) = (b.0 - a.0, b.1 - a.1);
    let t = (((x - a.0) * dx + (y - a.1) * dy) / (dx * dx + dy * dy)).clamp(0.0, 1.0);
    circle(x, y, a.0 + t * dx, a.1 + t * dy, r)
}

fn cloud(x: f32, y: f32) -> f32 {
    segment(x, y, (0.24, 0.62), (0.76, 0.62), 0.17)
        .min(circle(x, y, 0.42, 0.43, 0.22))
        .min(circle(x, y, 0.65, 0.50, 0.16))
}

fn symbol(health: Health, x: f32, y: f32) -> f32 {
    let line = |a, b| segment(x, y, a, b, 0.032);
    match health {
        Health::Ok => f32::MAX,
        Health::Busy => line((0.76, 0.66), (0.76, 0.86)).min(line((0.67, 0.75), (0.76, 0.66))).min(line((0.85, 0.75), (0.76, 0.66))),
        Health::Paused => line((0.71, 0.68), (0.71, 0.84)).min(line((0.81, 0.68), (0.81, 0.84))),
        Health::Problem => line((0.76, 0.65), (0.76, 0.77)).min(circle(x, y, 0.76, 0.86, 0.036)),
        Health::Offline => line((0.69, 0.69), (0.83, 0.83)).min(line((0.83, 0.69), (0.69, 0.83))),
    }
}

fn draw(size: i32, health: Health) -> Icon {
    let (body, badge) = match health {
        Health::Ok => (BLUE, None),
        Health::Busy => (BLUE, Some([60.0, 105.0, 215.0])),
        Health::Paused => (GREY, Some(AMBER)),
        Health::Problem => (BLUE, Some(RED)),
        Health::Offline => (GREY, Some([95.0, 100.0, 115.0])),
    };
    let scale = size as f32;
    let cover = |distance: f32| (0.5 - distance * scale).clamp(0.0, 1.0);
    let mut data = Vec::with_capacity((size * size * 4) as usize);
    for row in 0..size {
        for column in 0..size {
            let (x, y) = ((column as f32 + 0.5) / scale, (row as f32 + 0.5) / scale);
            let (mut color, mut alpha) = (body, cover(cloud(x, y)));
            if let Some(badge) = badge {
                let disc = circle(x, y, 0.76, 0.76, 0.22);
                alpha *= 1.0 - cover(disc - 0.05); // Gap around the badge
                let (inside, mark) = (cover(disc), cover(symbol(health, x, y)));
                if inside > 0.0 {
                    color = std::array::from_fn(|i| badge[i] + (WHITE[i] - badge[i]) * mark);
                    alpha = alpha.max(inside);
                }
            }
            data.extend([alpha * 255.0, color[0], color[1], color[2]].map(|v| v.round() as u8)); // ARGB
        }
    }
    Icon { width: size, height: size, data }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_state_has_a_distinct_well_formed_icon() {
        let states = [Health::Ok, Health::Busy, Health::Paused, Health::Problem, Health::Offline];
        let icons: Vec<_> = states.iter().map(|s| draw(32, *s).data).collect();
        for (i, icon) in icons.iter().enumerate() {
            assert_eq!(icon.len(), 32 * 32 * 4);
            assert_eq!(icon[0], 0, "the corner must be transparent");
            assert!(icons[..i].iter().all(|other| other != icon));
        }
    }

    /// Writes the icons as PAM files to look at them: PREVIEW=dir cargo test preview
    #[test]
    fn preview() {
        let Some(dir) = std::env::var_os("PREVIEW") else { return };
        for state in [Health::Ok, Health::Busy, Health::Paused, Health::Problem, Health::Offline] {
            let icon = draw(96, state);
            let mut file = b"P7\nWIDTH 96\nHEIGHT 96\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n".to_vec();
            file.extend(icon.data.chunks(4).flat_map(|p| [p[1], p[2], p[3], p[0]]));
            std::fs::write(std::path::Path::new(&dir).join(format!("{state:?}.pam")), file).unwrap();
        }
    }
}
