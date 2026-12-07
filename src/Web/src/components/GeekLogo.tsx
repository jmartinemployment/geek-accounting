/**
 * The Geek @ Your Spot logo. Dark text on a light screen, white text on a dark one: the app sets
 * data-scheme on <html>, and Tailwind's dark: variant reads it (src/index.css).
 */
export function GeekLogo({ className }: { className?: string }) {
  const size = className ?? 'h-8 w-auto';
  return (
    <>
      <img src="/geek-logo.svg" alt="Geek @ Your Spot" className={`${size} dark:hidden`} />
      <img src="/geek-logo-white.svg" alt="Geek @ Your Spot" className={`${size} hidden dark:inline-block`} />
    </>
  );
}
