export function attachSignInChart(line, days, formatPoint) {
  let plottedDays = line?.dataset.signinLine === 'week' ? days.slice(-7) : days
  function drawLine(entries) {
    if (!line) return
    plottedDays = entries
    const width = Math.max(16, line.clientWidth)
    const height = line.clientHeight
    const report = line.dataset.signinLine !== 'week'
    const peak = entries.reduce((maximum, day) => Math.max(maximum, day.signIns), 1)
    const step = Math.max(1, Math.ceil(peak / 4))
    const max = report ? step * 4 : peak
    const left = report ? 12 + String(max).length * 7 : 4
    const points = entries.map((day, index) => ({
      x: entries.length === 1 ? width / 2 : left + index * (width - left - 4) / (entries.length - 1),
      y: height - 5 - day.signIns / max * (height - 12),
    }))
    const ns = 'http://www.w3.org/2000/svg'
    const svg = document.createElementNS(ns, 'svg')
    svg.setAttribute('viewBox', `0 0 ${width} ${height}`)
    svg.setAttribute('aria-hidden', 'true')
    if (report) {
      for (let value = 0; value <= max; value += step) {
        const y = height - 5 - value / max * (height - 12)
        const label = document.createElementNS(ns, 'text')
        label.setAttribute('x', left - 7)
        label.setAttribute('y', y + 3)
        label.textContent = value
        const grid = document.createElementNS(ns, 'line')
        grid.setAttribute('x1', left)
        grid.setAttribute('x2', width - 4)
        grid.setAttribute('y1', y)
        grid.setAttribute('y2', y)
        svg.append(grid, label)
      }
    }
    const path = document.createElementNS(ns, 'path')
    let curve = `M ${points[0].x} ${points[0].y}`
    points.slice(1).forEach((point, index) => {
      const prev = points[index]
      const mid = (prev.x + point.x) / 2
      curve += ` C ${mid} ${prev.y}, ${mid} ${point.y}, ${point.x} ${point.y}`
    })
    path.setAttribute('d', curve)
    path.setAttribute('pathLength', '1')
    svg.append(path)
    points.forEach((point, index) => {
      const dot = document.createElementNS(ns, 'circle')
      dot.setAttribute('cx', point.x)
      dot.setAttribute('cy', point.y)
      dot.setAttribute('r', '2.5')
      svg.append(dot)
    })
    const dots = svg.querySelectorAll('circle')
    const tip = document.createElement('div')
    tip.className = 'signin-tooltip'
    tip.hidden = true
    const date = document.createElement('span')
    const count = document.createElement('strong')
    tip.append(date, count)
    line.replaceChildren(svg, tip)
    let selected = entries.length - 1
    function select(index) {
      dots[selected].classList.remove('selected')
      selected = Math.min(entries.length - 1, Math.max(0, index))
      const day = entries[selected]
      const point = points[selected]
      dots[selected].classList.add('selected')
      date.textContent = formatPoint(day)
      count.textContent = day.signIns.toLocaleString('en-US') + (day.signIns === 1 ? ' sign-in' : ' sign-ins')
      line.setAttribute('aria-valuenow', selected)
      line.setAttribute('aria-valuetext', date.textContent + ', ' + count.textContent)
      tip.hidden = false
      tip.style.left = Math.max(0, Math.min(width - tip.offsetWidth, point.x - tip.offsetWidth / 2)) + 'px'
      tip.style.top = point.y - tip.offsetHeight - 8 + 'px'
    }
    function hide() {
      dots[selected].classList.remove('selected')
      tip.hidden = true
    }
    line.tabIndex = 0
    line.setAttribute('role', 'slider')
    line.setAttribute('aria-valuemin', 0)
    line.setAttribute('aria-valuemax', entries.length - 1)
    select(selected)
    hide()
    line.onpointermove = line.onpointerdown = event => {
      const x = event.clientX - line.getBoundingClientRect().left
      select(Math.round((x - left) / Math.max(1, width - left - 4) * (entries.length - 1)))
    }
    line.onpointerleave = line.onblur = hide
    line.onfocus = () => select(selected)
    line.onkeydown = event => {
      const positions = { ArrowLeft: selected - 1, ArrowRight: selected + 1, Home: 0, End: entries.length - 1 }
      if (event.key === 'Escape') hide()
      if (Object.hasOwn(positions, event.key)) {
        event.preventDefault()
        select(positions[event.key])
      }
    }
  }
  if (line) new ResizeObserver(() => drawLine(plottedDays)).observe(line)
  return drawLine
}
