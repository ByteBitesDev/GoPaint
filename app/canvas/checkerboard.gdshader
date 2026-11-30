// Transparency checkerboard drawn behind the canvas. Uses screen-space FRAGCOORD so squares keep a
// constant on-screen size regardless of zoom/rotation.
shader_type canvas_item;

uniform float cell_px = 8.0;
uniform vec4 light : source_color = vec4(0.80, 0.80, 0.80, 1.0);
uniform vec4 dark : source_color = vec4(0.62, 0.62, 0.62, 1.0);

void fragment() {
	vec2 cell = floor(FRAGCOORD.xy / cell_px);
	COLOR = mod(cell.x + cell.y, 2.0) < 1.0 ? light : dark;
}
