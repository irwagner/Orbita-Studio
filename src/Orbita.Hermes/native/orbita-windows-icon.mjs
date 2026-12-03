import { createHash, randomUUID } from 'node:crypto'
import { copyFile, readFile, rename, rm, stat, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { join, resolve } from 'node:path'
import { pathToFileURL } from 'node:url'

const desktop = resolve(process.argv[2])
const runtime = join(desktop, 'node_modules', 'electron')
const original = join(runtime, 'dist', 'electron.exe')
const product = join(runtime, 'dist', 'Orbita Studio.exe')
const icon = join(desktop, 'assets', 'orbita-icon.ico')
const stamp = `${product}.json`
const version = JSON.parse(await readFile(join(runtime, 'package.json'), 'utf8')).version
const source = await stat(original)
const signature = createHash('sha256')
  .update(await readFile(icon))
  .update(`${version}:${source.size}:${source.mtimeMs}:Orbita Studio`)
  .digest('hex')

if (await stat(product).catch(() => null) && (await readFile(stamp, 'utf8').catch(() => '')) === signature) {
  process.exit(0)
}

const dependency = createRequire(join(desktop, 'package.json'))
const { rcedit } = await import(pathToFileURL(dependency.resolve('rcedit')).href)
const temporary = join(runtime, 'dist', `orbita-${randomUUID()}.exe`)
try {
  await copyFile(original, temporary)
  await rcedit(temporary, { icon, 'version-string': {
    FileDescription: 'Orbita Studio', ProductName: 'Orbita Studio',
    InternalName: 'Orbita Studio', OriginalFilename: 'Orbita Studio.exe'
  } })
  await rename(temporary, product)
  await writeFile(stamp, signature)
} finally {
  await rm(temporary, { force: true })
}
