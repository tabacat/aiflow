import type { Attachment } from "svelte/attachments";

/**
 * For "Show in full": tells whether the box around the content cuts something off. The content is watched, not the box: the box does
 * not grow. While the box is expanded nothing is told: the button that folds it stays.
 */
export const clipping = (expanded: () => boolean, tell: (clipped: boolean) => void): Attachment<HTMLElement> => (content) => {
  const observer = new ResizeObserver(() => {
    const box = content.parentElement!;
    if (!expanded()) tell(box.scrollHeight > box.clientHeight + 1);
  });
  observer.observe(content);
  return () => observer.disconnect();
};
